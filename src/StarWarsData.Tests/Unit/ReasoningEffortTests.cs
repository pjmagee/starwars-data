using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using OpenAI;
using StarWarsData.Models;
using StarWarsData.Services;
using StarWarsData.Services.AI;
using StarWarsData.Services.AI.RequestContext;

namespace StarWarsData.Tests.Unit;

/// <summary>
/// Reasoning-effort policy (ADR-012, issue #42): settings → ChatOptions mapping, the
/// "Think harder" allow/clamp matrix, envelope parsing, guardrail stripping, rate-limit
/// weighting, and a wire-level check through the real OpenAI Responses adapter that
/// "none"/empty leaves the request untouched.
/// </summary>
[TestClass]
[TestCategory(TestTiers.Unit)]
public class ReasoningEffortTests
{
    public TestContext TestContext { get; set; } = null!;

    // ── ReasoningEffortOptions.Apply ─────────────────────────────────────

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("  ")]
    [DataRow("garbage")]
    public void Apply_EmptyOrUnknown_ReturnsSameInstanceUntouched(string? effort)
    {
        var options = new ChatOptions { Instructions = "x" };
        Assert.AreSame(options, ReasoningEffortOptions.Apply(options, effort));
        Assert.IsNull(options.Reasoning);
        Assert.IsNull(ReasoningEffortOptions.Apply(null, effort));
    }

    [TestMethod]
    [DataRow("none", ReasoningEffort.None)]
    [DataRow("NONE", ReasoningEffort.None)]
    [DataRow("low", ReasoningEffort.Low)]
    [DataRow("Medium", ReasoningEffort.Medium)]
    [DataRow(" high ", ReasoningEffort.High)]
    [DataRow("xhigh", ReasoningEffort.ExtraHigh)]
    public void Apply_Level_ClonesAndSetsReasoningEffort(string effort, ReasoningEffort expected)
    {
        var tools = new List<AITool> { AIFunctionFactory.Create(() => 1, "t") };
        var shared = new ChatOptions { Instructions = "x", Tools = tools };

        var applied = ReasoningEffortOptions.Apply(shared, effort);

        Assert.IsNotNull(applied);
        Assert.AreNotSame(shared, applied, "must never mutate the shared agent-level options");
        Assert.IsNull(shared.Reasoning);
        Assert.AreEqual(expected, applied.Reasoning?.Effort);
        Assert.AreEqual("x", applied.Instructions);
        Assert.AreEqual(1, applied.Tools?.Count);
    }

    [TestMethod]
    public void Apply_AboveNone_DropsSamplingParameters_NoneKeepsThem()
    {
        var shared = new ChatOptions { Temperature = 0f, TopP = 0.5f };

        var low = ReasoningEffortOptions.Apply(shared, "low")!;
        Assert.IsNull(low.Temperature, "reasoning models reject temperature once reasoning is on");
        Assert.IsNull(low.TopP);
        Assert.AreEqual(0f, shared.Temperature, "shared options untouched");

        var none = ReasoningEffortOptions.Apply(shared, "none")!;
        Assert.AreEqual(0f, none.Temperature);
        Assert.AreEqual(0.5f, none.TopP);
    }

    [TestMethod]
    public void Apply_PreservesReasoningOutput()
    {
        var applied = ReasoningEffortOptions.Apply(new ChatOptions { Reasoning = new ReasoningOptions { Output = ReasoningOutput.Summary } }, "high");
        Assert.AreEqual(ReasoningOutput.Summary, applied!.Reasoning!.Output);
        Assert.AreEqual(ReasoningEffort.High, applied.Reasoning.Effort);
    }

    [TestMethod]
    public void WithReasoningSummary_ClonesAndKeepsEffort()
    {
        var shared = ReasoningEffortOptions.Apply(new ChatOptions { Instructions = "x" }, "high")!;
        var withSummary = ReasoningEffortOptions.WithReasoningSummary(shared);

        Assert.AreNotSame(shared, withSummary);
        Assert.IsNull(shared.Reasoning!.Output, "must not mutate the input options");
        Assert.AreEqual(ReasoningEffort.High, withSummary.Reasoning!.Effort);
        Assert.AreEqual(ReasoningOutput.Summary, withSummary.Reasoning.Output);
        Assert.AreEqual("x", withSummary.Instructions);
    }

    // ── Allow / clamp matrix ─────────────────────────────────────────────

    [TestMethod]
    // anonymous: tag always ignored → surface default ("none" is an explicit level and is sent)
    [DataRow("none", null, false, "high", "none")]
    [DataRow("none", "low", false, "high", "none")]
    [DataRow("none", "high", false, "high", "none")]
    [DataRow("none", "garbage", false, "high", "none")]
    [DataRow("none", "xhigh", false, "high", "none")]
    [DataRow("low", "high", false, "high", "low")]
    [DataRow("", "high", false, "high", null)] // empty = model default = not sent
    [DataRow(null, null, false, "high", null)]
    // authenticated (incl. BYOK): raise up to the ceiling
    [DataRow("none", null, true, "high", "none")]
    [DataRow("none", "low", true, "high", "low")]
    [DataRow("none", "high", true, "high", "high")]
    [DataRow("none", "garbage", true, "high", "none")]
    [DataRow("none", "xhigh", true, "high", "high")] // clamped to ceiling
    [DataRow("none", "high", true, "medium", "medium")] // clamped to ceiling
    [DataRow("medium", "low", true, "high", "medium")] // never lowers the default
    [DataRow("none", "high", true, "none", "none")] // ceiling "none" disables elevation
    [DataRow("none", "high", true, "", "none")] // missing ceiling disables elevation
    [DataRow("", "high", true, "high", "high")]
    [DataRow("", "high", true, "", null)]
    public void Resolve_Matrix(string? surfaceDefault, string? requested, bool allowed, string? max, string? expected)
    {
        Assert.AreEqual(expected, ReasoningEffortOptions.Resolve(surfaceDefault, requested, allowed, max));
    }

    [TestMethod]
    public void IsElevated_OnlyWhenAboveDefault()
    {
        Assert.IsTrue(ReasoningEffortOptions.IsElevated("none", "high", true, "high"));
        Assert.IsFalse(ReasoningEffortOptions.IsElevated("none", "high", false, "high"));
        Assert.IsFalse(ReasoningEffortOptions.IsElevated("high", "high", true, "high"));
        Assert.IsFalse(ReasoningEffortOptions.IsElevated("none", "garbage", true, "high"));
    }

    // ── Envelope parsing ─────────────────────────────────────────────────

    [TestMethod]
    [DataRow("[EFFORT: high] hi", "high")]
    [DataRow("[effort:HIGH] hi", "high")]
    [DataRow("[EFFORT: Medium] hi", "medium")]
    [DataRow("[EFFORT: low] hi", "low")]
    [DataRow("[EFFORT: xhigh] hi", null)]
    [DataRow("[EFFORT: max] hi", null)]
    [DataRow("[EFFORT: none] hi", null)]
    [DataRow("[EFFORT: ] hi", null)]
    [DataRow("no tag", null)]
    [DataRow("[CONTINUITY: Canon] [PREFER: auto] [EFFORT: high] Who is Anakin?", "high")]
    [DataRow("[CONTINUITY: Canon] [PAGE:galaxy-map][SUBJECT:Tatooine #4321] [EFFORT: high] What is this?", "high")]
    [DataRow("[CONTINUITY: Legends] [PREFER: graph] Who is Revan? [EFFORT: high]", "high")]
    public void ParseEffort(string content, string? expected)
    {
        Assert.AreEqual(expected, AguiEnvelopeParserMiddleware.ParseEffort(content));
    }

    // ── Guardrail stripping ──────────────────────────────────────────────

    [TestMethod]
    [DataRow("[CONTINUITY: Canon] [PREFER: auto] [EFFORT: high] Who is Anakin?", "Who is Anakin?")]
    [DataRow("[EFFORT: high] [CONTINUITY: Canon] Who is Anakin?", "Who is Anakin?")]
    [DataRow("[CONTINUITY: Canon] Who is Anakin? [EFFORT: high]", "Who is Anakin?")]
    [DataRow("[CONTINUITY: Canon] [PREFER: auto] Who is Anakin?", "Who is Anakin?")]
    public void Guardrail_StripsEffortTag(string message, string expected)
    {
        Assert.AreEqual(expected, StarWarsTopicGuardrail.StripMetadataPrefixes(message));
    }

    // ── ReasoningEffortChatClient ────────────────────────────────────────

    [TestMethod]
    public async Task FixedSurface_Empty_PassesOptionsInstanceThrough()
    {
        var inner = new CapturingChatClient();
        var client = new ReasoningEffortChatClient(inner, "");
        var options = new ChatOptions { Instructions = "x" };

        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], options, TestContext.CancellationToken);

        Assert.AreSame(options, inner.LastOptions);
        Assert.IsNull(inner.LastOptions!.Reasoning);
    }

    [TestMethod]
    public async Task FixedSurface_Medium_AppliesEffort_IgnoresHttpContextTag()
    {
        var inner = new CapturingChatClient();
        // No accessor → a fixed surface such as the classifier: never elevated.
        var client = new ReasoningEffortChatClient(inner, "medium");

        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "[EFFORT: high] hi")], null, TestContext.CancellationToken);

        Assert.AreEqual(ReasoningEffort.Medium, inner.LastOptions?.Reasoning?.Effort);
        Assert.AreEqual("[EFFORT: high] hi", inner.LastMessages!.Single().Text, "fixed surfaces don't rewrite messages");
    }

    [TestMethod]
    [DataRow(null, false, ReasoningEffort.None, DisplayName = "anonymous + high tag → default (none, sent)")]
    [DataRow("user-1", false, ReasoningEffort.High, DisplayName = "authenticated + high tag → high")]
    [DataRow("user-1", true, ReasoningEffort.High, DisplayName = "BYOK + high tag → high")]
    public async Task InteractiveSurface_ElevatesOnlyWhenAllowed(string? userId, bool byok, ReasoningEffort? expected)
    {
        var inner = new CapturingChatClient();
        var http = CreateHttpContext(userId, byok, requestedEffort: "high");
        var client = new ReasoningEffortChatClient(inner, "none", new HttpContextAccessor { HttpContext = http }, "high");

        await client
            .GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "[CONTINUITY: Canon] [EFFORT: high] Who is Anakin?")], null, TestContext.CancellationToken)
            .ToChatResponseAsync(TestContext.CancellationToken);

        Assert.AreEqual(expected, inner.LastOptions?.Reasoning?.Effort);
        Assert.AreEqual("[CONTINUITY: Canon] Who is Anakin?", inner.LastMessages!.Single().Text, "the model never sees the [EFFORT:] control tag");
    }

    [TestMethod]
    [DataRow(null, null, DisplayName = "anonymous + high tag → no summary")]
    [DataRow("user-1", ReasoningOutput.Summary, DisplayName = "authenticated + high tag (elevated) → summary")]
    public async Task InteractiveSurface_RequestsSummaryOnlyWhenElevated(string? userId, ReasoningOutput? expected)
    {
        var inner = new CapturingChatClient();
        var http = CreateHttpContext(userId, false, requestedEffort: "high");
        var client = new ReasoningEffortChatClient(inner, "none", new HttpContextAccessor { HttpContext = http }, "high");

        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "[EFFORT: high] hi")], null, TestContext.CancellationToken);

        Assert.AreEqual(expected, inner.LastOptions?.Reasoning?.Output);
    }

    [TestMethod]
    public async Task InteractiveSurface_DefaultAlreadyHigh_NotElevated_NoSummary()
    {
        var inner = new CapturingChatClient();
        var http = CreateHttpContext("user-1", false, requestedEffort: "high");
        var client = new ReasoningEffortChatClient(inner, "high", new HttpContextAccessor { HttpContext = http }, "high");

        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "[EFFORT: high] hi")], null, TestContext.CancellationToken);

        Assert.AreEqual(ReasoningEffort.High, inner.LastOptions?.Reasoning?.Effort);
        Assert.IsNull(inner.LastOptions?.Reasoning?.Output, "surface-default effort never asks for a summary");
    }

    [TestMethod]
    public void StripEffortTags_UntaggedMessages_ReturnsSameList()
    {
        var msgs = new List<ChatMessage> { new(ChatRole.User, "[CONTINUITY: Canon] hi"), new(ChatRole.Assistant, "hello") };
        Assert.AreSame(msgs, ReasoningEffortChatClient.StripEffortTags(msgs));
    }

    [TestMethod]
    public void IsElevationAllowed_Matrix()
    {
        Assert.IsFalse(ReasoningEffortChatClient.IsElevationAllowed(null));
        Assert.IsFalse(ReasoningEffortChatClient.IsElevationAllowed(CreateHttpContext(null, false, null)));
        Assert.IsTrue(ReasoningEffortChatClient.IsElevationAllowed(CreateHttpContext("u", false, null)));
        Assert.IsTrue(ReasoningEffortChatClient.IsElevationAllowed(CreateHttpContext("u", true, null)));
    }

    // ── Rate-limit weighting ─────────────────────────────────────────────

    [TestMethod]
    [DataRow(null, "high", 1, DisplayName = "anonymous + tag → 1 (tag ignored)")]
    [DataRow("u", null, 1, DisplayName = "authenticated, no tag → 1")]
    [DataRow("u", "high", 2, DisplayName = "authenticated + high → weight")]
    [DataRow("u", "garbage", 1, DisplayName = "authenticated + invalid (parser yields null) → 1")]
    public void ThinkHarderPolicy_RateLimitWeight(string? userId, string? requested, int expected)
    {
        var settings = new SettingsOptions();
        var http = CreateHttpContext(userId, false, ReasoningEffortOptions.Normalize(requested) is "low" or "medium" or "high" ? requested : null);
        Assert.AreEqual(expected, ThinkHarderPolicy.RateLimitWeight(http, settings));
    }

    [TestMethod]
    public void ThinkHarderPolicy_NoElevation_WhenSurfaceDefaultAlreadyHigh()
    {
        var settings = new SettingsOptions { AskReasoningEffort = "high" };
        Assert.AreEqual(1, ThinkHarderPolicy.RateLimitWeight(CreateHttpContext("u", false, "high"), settings));
    }

    [TestMethod]
    public void ThinkHarderPolicy_CopilotPath_UsesCopilotDefault()
    {
        var settings = new SettingsOptions { AskReasoningEffort = "none", CopilotReasoningEffort = "high" };
        var http = CreateHttpContext("u", false, "high", path: "/copilot/stream");
        Assert.AreEqual(1, ThinkHarderPolicy.RateLimitWeight(http, settings));
        Assert.AreEqual("high", ThinkHarderPolicy.EffectiveEffort(http, settings));
    }

    // ── Wire level: real OpenAI Responses adapter ────────────────────────

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("garbage")]
    public async Task Wire_EmptyOrUnknown_RequestIdenticalToUnwrapped(string? effort)
    {
        var baseline = await CaptureResponsesRequestAsync(c => c);
        var wrapped = await CaptureResponsesRequestAsync(c => new ReasoningEffortChatClient(c, effort));

        Assert.AreEqual(baseline, wrapped);
        Assert.IsFalse(JsonDocument.Parse(wrapped).RootElement.TryGetProperty("reasoning", out _), wrapped);
    }

    [TestMethod]
    public async Task Wire_None_SendsReasoningEffortNone()
    {
        // ADR-012 amendment: "none" is an explicit level (gpt-6-luna / gpt-6.1-terra default to medium).
        var body = await CaptureResponsesRequestAsync(c => new ReasoningEffortChatClient(c, "none"));
        using var doc = JsonDocument.Parse(body);
        Assert.AreEqual("none", doc.RootElement.GetProperty("reasoning").GetProperty("effort").GetString(), body);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    public async Task Wire_FullStack_EmptyEffortAndTier_ByteIdenticalToUnwrapped(string? value)
    {
        // gpt-5.4-mini + empty effort + empty tier must produce exactly the pre-#42 request.
        var baseline = await CaptureResponsesRequestAsync(c => c);
        var wrapped = await CaptureResponsesRequestAsync(c => new ReasoningEffortChatClient(new ServiceTierChatClient(c, value), value));

        Assert.AreEqual(baseline, wrapped);
        using var doc = JsonDocument.Parse(wrapped);
        Assert.IsFalse(doc.RootElement.TryGetProperty("reasoning", out _), wrapped);
        Assert.IsFalse(doc.RootElement.TryGetProperty("service_tier", out _), wrapped);
    }

    // ── Service tier (ADR-012 amendment) ─────────────────────────────────

    [TestMethod]
    [DataRow("default", "default")]
    [DataRow("Flex", "flex")]
    [DataRow(" priority ", "priority")]
    [DataRow("auto", "auto")]
    public async Task Wire_ServiceTier_SendsServiceTier(string tier, string expected)
    {
        var body = await CaptureResponsesRequestAsync(c => new ServiceTierChatClient(c, tier));
        using var doc = JsonDocument.Parse(body);
        Assert.AreEqual(expected, doc.RootElement.GetProperty("service_tier").GetString(), body);
    }

    [TestMethod]
    public async Task Wire_ServiceTierAndEffort_Combined()
    {
        var body = await CaptureResponsesRequestAsync(c => new ReasoningEffortChatClient(new ServiceTierChatClient(c, "default"), "low"));
        using var doc = JsonDocument.Parse(body);
        Assert.AreEqual("default", doc.RootElement.GetProperty("service_tier").GetString(), body);
        Assert.AreEqual("low", doc.RootElement.GetProperty("reasoning").GetProperty("effort").GetString(), body);
        Assert.AreEqual("sys", doc.RootElement.GetProperty("instructions").GetString(), body);
    }

    [TestMethod]
    public void ServiceTier_Apply_EmptyReturnsSameInstance_LevelClones()
    {
        var shared = new ChatOptions { Instructions = "x" };
        Assert.AreSame(shared, ServiceTierChatClient.Apply(shared, null));
        Assert.AreSame(shared, ServiceTierChatClient.Apply(shared, " "));

        var applied = ServiceTierChatClient.Apply(shared, "flex");
        Assert.AreNotSame(shared, applied);
        Assert.IsNull(shared.RawRepresentationFactory, "must never mutate the shared agent-level options");
        Assert.IsNotNull(applied!.RawRepresentationFactory);
    }

    [TestMethod]
    public void ServiceTier_Apply_PreservesExistingRawFactory()
    {
        var options = new ChatOptions { RawRepresentationFactory = _ => new OpenAI.Responses.CreateResponseOptions { MaxOutputTokenCount = 42 } };
        var raw = (OpenAI.Responses.CreateResponseOptions)ServiceTierChatClient.Apply(options, "default")!.RawRepresentationFactory!(null!)!;
        Assert.AreEqual(42, raw.MaxOutputTokenCount);
        Assert.AreEqual(new OpenAI.Responses.ResponseServiceTier("default"), raw.ServiceTier);
    }

    [TestMethod]
    [DataRow(429, "Resource Unavailable")]
    [DataRow(408, "timeout")]
    [DataRow(400, "Unsupported value: 'service_tier' flex is not available for this model")]
    public async Task Flex_Unavailable_FallsBackToDefaultTier(int status, string message)
    {
        var handler = new CaptureHandler(firstStatus: (HttpStatusCode)status, firstMessage: message);
        await SendThroughAsync(handler, c => new ServiceTierChatClient(c, "flex"));

        Assert.HasCount(2, handler.Bodies);
        Assert.AreEqual("flex", JsonDocument.Parse(handler.Bodies[0]).RootElement.GetProperty("service_tier").GetString());
        Assert.AreEqual("default", JsonDocument.Parse(handler.Bodies[1]).RootElement.GetProperty("service_tier").GetString());
    }

    [TestMethod]
    public async Task Flex_Streaming_Unavailable_FallsBackToDefaultTier()
    {
        var handler = new CaptureHandler(firstStatus: HttpStatusCode.TooManyRequests, firstMessage: "Resource Unavailable");
        await SendThroughAsync(handler, c => new ServiceTierChatClient(c, "flex"), streaming: true);

        Assert.HasCount(2, handler.Bodies);
        Assert.AreEqual("default", JsonDocument.Parse(handler.Bodies[1]).RootElement.GetProperty("service_tier").GetString());
    }

    [TestMethod]
    public async Task Default_Tier_429_DoesNotRetry()
    {
        var handler = new CaptureHandler(firstStatus: HttpStatusCode.TooManyRequests, firstMessage: "rate limited");
        await SendThroughAsync(handler, c => new ServiceTierChatClient(c, "default"));
        Assert.HasCount(1, handler.Bodies);
    }

    [TestMethod]
    public async Task Wire_High_SendsReasoningEffortHigh()
    {
        var body = await CaptureResponsesRequestAsync(c => new ReasoningEffortChatClient(c, "high"));
        using var doc = JsonDocument.Parse(body);
        Assert.AreEqual("high", doc.RootElement.GetProperty("reasoning").GetProperty("effort").GetString(), body);
    }

    [TestMethod]
    public async Task Wire_FixedSurfaceHigh_NoReasoningSummary()
    {
        var body = await CaptureResponsesRequestAsync(c => new ReasoningEffortChatClient(c, "high"));
        using var doc = JsonDocument.Parse(body);
        Assert.IsFalse(doc.RootElement.GetProperty("reasoning").TryGetProperty("summary", out var s) && s.ValueKind != JsonValueKind.Null, body);
    }

    [TestMethod]
    public async Task Wire_ThinkHarderElevated_SendsReasoningEffortAndSummary()
    {
        var http = CreateHttpContext("user-1", false, requestedEffort: "high");
        var body = await CaptureResponsesRequestAsync(c => new ReasoningEffortChatClient(c, "none", new HttpContextAccessor { HttpContext = http }, "high"));
        using var doc = JsonDocument.Parse(body);
        var reasoning = doc.RootElement.GetProperty("reasoning");
        Assert.AreEqual("high", reasoning.GetProperty("effort").GetString(), body);
        Assert.IsFalse(string.IsNullOrEmpty(reasoning.GetProperty("summary").GetString()), body);
        TestContext.WriteLine(body);
    }

    [TestMethod]
    [DataRow(null, "high", DisplayName = "anonymous + tag")]
    [DataRow("user-1", null, DisplayName = "authenticated, no tag")]
    public async Task Wire_InteractiveNotElevated_RequestIdenticalToUnwrapped(string? userId, string? requested)
    {
        // Empty surface default = "model default" (ADR-012 amendment): nothing is sent, so a
        // non-elevated request must be byte-identical to an unwrapped client (no summary either).
        var http = CreateHttpContext(userId, false, requestedEffort: requested);
        var baseline = await CaptureResponsesRequestAsync(c => c);
        var wrapped = await CaptureResponsesRequestAsync(c => new ReasoningEffortChatClient(c, "", new HttpContextAccessor { HttpContext = http }, "high"));

        Assert.AreEqual(baseline, wrapped);
    }

    [TestMethod]
    [DataRow(null, "high", DisplayName = "anonymous + tag")]
    [DataRow("user-1", null, DisplayName = "authenticated, no tag")]
    public async Task Wire_InteractiveNotElevated_ExplicitNone_SendsNoneWithoutSummary(string? userId, string? requested)
    {
        // Explicit "none" surface default is now sent (gpt-6.x defaults to medium), but a
        // non-elevated request must never ask for a reasoning summary.
        var http = CreateHttpContext(userId, false, requestedEffort: requested);
        var body = await CaptureResponsesRequestAsync(c => new ReasoningEffortChatClient(c, "none", new HttpContextAccessor { HttpContext = http }, "high"));
        using var doc = JsonDocument.Parse(body);
        var reasoning = doc.RootElement.GetProperty("reasoning");
        Assert.AreEqual("none", reasoning.GetProperty("effort").GetString(), body);
        Assert.IsFalse(reasoning.TryGetProperty("summary", out _), body);
    }

    async Task<string> CaptureResponsesRequestAsync(Func<IChatClient, IChatClient> wrap)
    {
        var handler = new CaptureHandler();
        await SendThroughAsync(handler, wrap);
        Assert.IsNotNull(handler.Body, "no request was sent");
        return handler.Body;
    }

    async Task SendThroughAsync(CaptureHandler handler, Func<IChatClient, IChatClient> wrap, bool streaming = false)
    {
        var openAi = new OpenAIClient(
            new ApiKeyCredential("sk-test"),
            new OpenAIClientOptions { Transport = new HttpClientPipelineTransport(new HttpClient(handler)), RetryPolicy = new ClientRetryPolicy(0) }
        );
        var client = wrap(openAi.GetResponsesClient().AsIChatClient("gpt-5.4-mini"));
        try
        {
            ChatMessage[] messages = [new ChatMessage(ChatRole.User, "hi")];
            var options = new ChatOptions { Instructions = "sys" };
            if (streaming)
                await client.GetStreamingResponseAsync(messages, options, TestContext.CancellationToken).ToChatResponseAsync(TestContext.CancellationToken);
            else
                await client.GetResponseAsync(messages, options, TestContext.CancellationToken);
        }
        catch (ClientResultException)
        {
            // Expected — the handler answers 400 after capturing the body.
        }
    }

    /// <summary>
    /// Captures every request body. Answers <paramref name="firstStatus"/> to the first request (when
    /// set) and a plain 400 "captured" to the rest.
    /// </summary>
    sealed class CaptureHandler(HttpStatusCode? firstStatus = null, string? firstMessage = null) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];
        public string? Body => Bodies.LastOrDefault();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));
            var (status, message) = Bodies.Count == 1 && firstStatus is { } s ? (s, firstMessage ?? "first") : (HttpStatusCode.BadRequest, "captured");
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { error = new { message, type = "invalid_request_error" } }), Encoding.UTF8, "application/json"),
            };
        }
    }

    // ── helpers ──────────────────────────────────────────────────────────

    internal static DefaultHttpContext CreateHttpContext(string? userId, bool byok, string? requestedEffort, string path = "/kernel/stream")
    {
        var services = new ServiceCollection();
        services.AddScoped<CurrentRequestContext>();
        var sp = services.BuildServiceProvider().CreateScope().ServiceProvider;
        sp.GetRequiredService<CurrentRequestContext>().ReasoningEffort = requestedEffort;

        var http = new DefaultHttpContext { RequestServices = sp };
        http.Request.Method = "POST";
        http.Request.Path = path;
        if (userId is not null)
            http.Request.Headers["X-User-Id"] = userId;
        if (byok)
            http.Items["HasByok"] = true;
        return http;
    }

    sealed class CapturingChatClient : IChatClient
    {
        public ChatOptions? LastOptions { get; private set; }
        public IReadOnlyList<ChatMessage>? LastMessages { get; private set; }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            LastMessages = messages.ToList();
            LastOptions = options;
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default
        )
        {
            LastMessages = messages.ToList();
            LastOptions = options;
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "ok");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }
}
