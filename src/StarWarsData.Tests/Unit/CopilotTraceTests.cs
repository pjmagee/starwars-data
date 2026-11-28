using System.Runtime.CompilerServices;
using System.Text.Json;
using AGUI.Client;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Hosting.AGUI.AspNetCore;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using StarWarsData.Models;
using StarWarsData.Models.Entities;
using StarWarsData.Services.AI.RequestContext;
using StarWarsData.Services.Chat.CopilotTraces;
using StarWarsData.Tests.Infrastructure.Evals;

namespace StarWarsData.Tests.Unit;

/// <summary>
/// Copilot trace persistence (spec 046 FR-7): what is recorded for a <c>/copilot/stream</c>
/// request and — just as important — what is not. The end-to-end tests host the real AG-UI server
/// in-process with the real middleware and a scripted model, the same way
/// <see cref="AguiWireContractTests"/> does.
/// </summary>
[TestClass]
[TestCategory(TestTiers.Unit)]
public class CopilotTraceTests
{
    const string PrivatePrompt = "ZEBRA-PRIVATE-QUESTION take me there";
    const string PrivateSelection = "SELECTED-PRIVATE-TEXT";
    const string PrivateArg = "ARG-PRIVATE-VALUE";
    const string PrivateResult = "RESULT-PRIVATE-VALUE";
    const string PrivateAnswer = "ANSWER-PRIVATE-TEXT";
    const string UserId = "user-7f3c-private-id";

    public TestContext TestContext { get; set; } = null!;

    CancellationToken Ct => TestContext.CancellationToken;

    // ── request facts ────────────────────────────────────────────────────────────────────

    [TestMethod]
    public void Facts_FirstRequestOfATurn()
    {
        var facts = Parse(
            """
            {
              "threadId": "thread-abc",
              "messages": [
                { "role": "user", "content": "[CONTINUITY: Canon] [PAGE: galaxy-map] [SUBJECT: CelestialBody #452688 \"Tatooine\"] [FACETS: mode=explore] [SELECTION: \"twin suns\"] what is this?" }
              ],
              "tools": [ { "name": "galaxy_map_navigate" }, { "name": "sp4_open_wookieepedia_article" } ]
            }
            """
        );

        Assert.AreEqual(1, facts.TurnIndex);
        Assert.IsFalse(facts.Continuation);
        Assert.AreEqual("what is this?".Length, facts.PromptChars);
        Assert.AreEqual("CelestialBody", facts.SubjectKind);
        Assert.IsTrue(facts.HasSelection);
        Assert.AreEqual(2, facts.ClientToolsDeclared);
        Assert.IsEmpty(facts.ClientToolCalls);
        Assert.AreEqual(CopilotTraceRequestFacts.HashKey("thread-abc"), facts.ConversationKey);
        Assert.HasCount(16, facts.ConversationKey!);
        Assert.DoesNotContain("thread-abc", facts.ConversationKey!);
    }

    [TestMethod]
    public void Facts_ContinuationListsOnlyCompletedClientToolCallsOfThisTurn()
    {
        var facts = Parse(
            """
            {
              "threadId": "t",
              "messages": [
                { "role": "user", "content": "[CONTINUITY: Both] [PAGE: galaxy-map] zoom out" },
                { "role": "assistant", "toolCalls": [ { "id": "old", "type": "function", "function": { "name": "galaxy_map_go_overview", "arguments": "{}" } } ] },
                { "role": "tool", "toolCallId": "old", "content": "\"Zoomed out.\"" },
                { "role": "assistant", "content": "Done." },
                { "role": "user", "content": "[CONTINUITY: Both] [PAGE: galaxy-map] take me to Tatooine" },
                { "role": "assistant", "toolCalls": [
                    { "id": "s1", "type": "function", "function": { "name": "search_entities", "arguments": "{\"query\":\"Tatooine\"}" } },
                    { "id": "c1", "type": "function", "function": { "name": "galaxy_map_navigate", "arguments": "{\"pageId\":452688}" } },
                    { "id": "c2", "type": "function", "function": { "name": "galaxy_map_open_details", "arguments": "{\"pageId\":452688}" } } ] },
                { "role": "tool", "toolCallId": "s1", "content": "[]" },
                { "role": "tool", "toolCallId": "c1", "content": "\"Navigated.\"" }
              ],
              "tools": [ { "name": "galaxy_map_navigate" }, { "name": "galaxy_map_go_overview" }, { "name": "galaxy_map_open_details" } ]
            }
            """
        );

        Assert.AreEqual(2, facts.TurnIndex);
        Assert.IsTrue(facts.Continuation);
        Assert.AreEqual(8, facts.HistoryMessages);
        // Not the earlier turn's call, not the server tool, not the call still awaiting a result.
        CollectionAssert.AreEqual(new[] { "galaxy_map_navigate" }, facts.ClientToolCalls.ToArray());
        Assert.IsNull(facts.SubjectKind);
    }

    [TestMethod]
    [DataRow("[]")]
    [DataRow("{}")]
    [DataRow("""{"messages":"nope","tools":7}""")]
    public void Facts_MalformedBodiesDegradeToEmpty(string body)
    {
        var facts = Parse(body);
        Assert.AreEqual(0, facts.TurnIndex);
        Assert.IsNull(facts.ConversationKey);
    }

    // ── row assembly + storage shape ─────────────────────────────────────────────────────

    [TestMethod]
    public void Build_RollsUpSpansAndSetsExpiry()
    {
        var collector = new CopilotTraceCollector();
        var t0 = new DateTime(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc);
        collector.AddModel(new CopilotTraceCollector.ModelSpan(t0, "gpt-6-luna", Agent: false, 450, 0, 30, 0));
        collector.AddTool(new CopilotTraceCollector.ToolSpan(t0.AddSeconds(3), "get_entity_properties", 40, CopilotTraceOutcomes.ToolOk));
        collector.AddTool(new CopilotTraceCollector.ToolSpan(t0.AddSeconds(2), "search_entities", 120, CopilotTraceOutcomes.ToolEmpty));
        collector.AddModel(new CopilotTraceCollector.ModelSpan(t0.AddSeconds(1), "gpt-6-luna", Agent: true, 15_000, 14_000, 25, 0));
        collector.AddModel(new CopilotTraceCollector.ModelSpan(t0.AddSeconds(4), "gpt-6-luna", Agent: true, 16_000, 15_000, 80, 0));
        var request = new CurrentRequestContext
        {
            Continuity = Continuity.Canon,
            Page = "knowledge-graph",
            SubjectId = 452893,
        };

        var trace = CopilotTraceBuilder.Build(
            CopilotTraceRequestFacts.Empty with
            {
                TurnIndex = 1,
                SubjectKind = "Character",
                PromptChars = 16,
            },
            request,
            collector,
            authenticated: true,
            byok: false,
            statusCode: 200,
            CopilotTraceOutcomes.Completed,
            durationMs: 5200,
            createdAt: t0,
            retentionDays: 90
        );

        CollectionAssert.AreEqual(new[] { "search_entities", "get_entity_properties" }, trace.ServerToolCalls.Select(t => t.Name).ToArray(), "tools are stored in start order");
        Assert.AreEqual(1, trace.EmptyResults);
        Assert.AreEqual(0, trace.ToolErrors);
        Assert.AreEqual(2, trace.ModelCalls);
        Assert.AreEqual(1, trace.AuxModelCalls);
        Assert.AreEqual(31_000, trace.InputTokens, "classifier tokens are not the agent's");
        Assert.AreEqual(29_000, trace.CachedInputTokens);
        Assert.AreEqual("gpt-6-luna", trace.Model);
        Assert.IsFalse(trace.Blocked);
        Assert.AreEqual("Canon", trace.Continuity);
        Assert.AreEqual("knowledge-graph", trace.Page);
        Assert.AreEqual(452893, trace.SubjectId);
        Assert.AreEqual(t0.AddDays(90), trace.ExpiresAt);
    }

    [TestMethod]
    public void Build_GuardrailRefusal_IsBlocked()
    {
        var collector = new CopilotTraceCollector();
        collector.AddModel(new CopilotTraceCollector.ModelSpan(DateTime.UtcNow, "gpt-6-luna", Agent: false, 450, 0, 30, 0));

        var trace = CopilotTraceBuilder.Build(CopilotTraceRequestFacts.Empty, null, collector, false, false, 200, CopilotTraceOutcomes.Completed, 1500, DateTime.UtcNow, 90);

        Assert.IsTrue(trace.Blocked);
        Assert.AreEqual("Both", trace.Continuity);
        Assert.IsNull(trace.Page);
    }

    [TestMethod]
    public void Bson_RoundTrips_AndHasNoFieldThatCouldHoldUserContent()
    {
        var trace = new CopilotTrace
        {
            CreatedAt = new DateTime(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc),
            ExpiresAt = new DateTime(2027, 2, 26, 12, 0, 0, DateTimeKind.Utc),
            ConversationKey = "0123456789abcdef",
            TurnIndex = 2,
            Page = "galaxy-map",
            SubjectKind = "CelestialBody",
            SubjectId = 452688,
            ClientToolCalls = ["galaxy_map_navigate"],
            ServerToolCalls = [new CopilotTraceToolCall("search_entities", 120, CopilotTraceOutcomes.ToolEmpty)],
        };

        var doc = trace.ToBsonDocument();
        var back = BsonSerializer.Deserialize<CopilotTrace>(doc);

        Assert.AreEqual(trace.Id, back.Id);
        Assert.AreEqual(trace.ExpiresAt, back.ExpiresAt);
        Assert.AreEqual(new CopilotTraceToolCall("search_entities", 120, "empty"), back.ServerToolCalls.Single());
        Assert.AreEqual("search_entities", doc["serverToolCalls"][0]["name"].AsString);
        Assert.IsTrue(doc["expiresAt"].IsValidDateTime, "the TTL index needs a BSON date");

        // The schema is the privacy contract: a new free-text or identity field must be a
        // deliberate decision (Privacy page + export/erasure), not a drive-by addition.
        string[] allowed =
        [
            "_id",
            "createdAt",
            "expiresAt",
            "surface",
            "conversationKey",
            "turnIndex",
            "continuation",
            "authenticated",
            "byok",
            "page",
            "subjectKind",
            "subjectId",
            "continuity",
            "hasSelection",
            "promptChars",
            "historyMessages",
            "clientToolsDeclared",
            "clientToolCalls",
            "serverToolCalls",
            "emptyResults",
            "toolErrors",
            "modelCalls",
            "auxModelCalls",
            "inputTokens",
            "cachedInputTokens",
            "outputTokens",
            "reasoningTokens",
            "blocked",
            "durationMs",
            "statusCode",
            "outcome",
        ];
        CollectionAssert.AreEquivalent(allowed, doc.Names.ToArray());
        CollectionAssert.AreEquivalent(new[] { "name", "ms", "outcome" }, doc["serverToolCalls"][0].AsBsonDocument.Names.ToArray());
    }

    // ── end to end through the real middleware ───────────────────────────────────────────

    [TestMethod]
    public async Task EndToEnd_RecordsToolSequenceAndContext_ButNoUserContentOrIdentity()
    {
        var search = AIFunctionFactory.Create((string query) => Array.Empty<string>(), "search_entities", "Search.");
        var details = AIFunctionFactory.Create((int pageId) => $"{{\"pageId\":{pageId},\"name\":\"{PrivateResult}\"}}", "get_entity_properties", "Details.");
        var navigate = AIFunctionFactory.Create((int pageId) => "Navigated.", "galaxy_map_navigate", "Navigate.");

        // POST 1: search (empty) → details → client tool call. POST 2 (tool result): final text.
        var model = new ScriptedModel(messages =>
        {
            var results = messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Select(r => r.CallId).ToHashSet();
            if (results.Contains("c1"))
                return [new TextContent(PrivateAnswer)];
            if (results.Contains("s2"))
                return [new FunctionCallContent("c1", "galaxy_map_navigate", new Dictionary<string, object?> { ["pageId"] = 452688 })];
            if (results.Contains("s1"))
                return [new FunctionCallContent("s2", "get_entity_properties", new Dictionary<string, object?> { ["pageId"] = 452688 })];
            return [new FunctionCallContent("s1", "search_entities", new Dictionary<string, object?> { ["query"] = PrivateArg })];
        });
        await using var host = await TraceHost.StartAsync(model, [search, details]);

        var client = host.CreateCopilotClient(UserId).AsBuilder().UseFunctionInvocation().Build();
        var message = $"[CONTINUITY: Canon] [PAGE: galaxy-map] [SUBJECT: CelestialBody #452688 \"Tatooine\"] [SELECTION: \"{PrivateSelection}\"] {PrivatePrompt}";
        var updates = new List<ChatResponseUpdate>();
        await foreach (var u in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, message)], new ChatOptions { Tools = [navigate] }, Ct))
            updates.Add(u);
        Assert.Contains(PrivateAnswer, updates.ToChatResponse().Text);

        var traces = await host.Sink.WaitForAsync(2, Ct);
        var first = traces.Single(t => !t.Continuation);
        var second = traces.Single(t => t.Continuation);

        CollectionAssert.AreEqual(new[] { "search_entities", "get_entity_properties" }, first.ServerToolCalls.Select(t => t.Name).ToArray());
        CollectionAssert.AreEqual(new[] { "empty", "ok" }, first.ServerToolCalls.Select(t => t.Outcome).ToArray());
        Assert.AreEqual(1, first.EmptyResults);
        Assert.IsEmpty(first.ClientToolCalls);
        Assert.AreEqual(3, first.ModelCalls);
        Assert.AreEqual(3 * ScriptedModel.InputTokensPerCall, first.InputTokens);
        Assert.AreEqual(ScriptedModel.ModelId, first.Model);
        Assert.AreEqual(1, first.TurnIndex);
        Assert.AreEqual("galaxy-map", first.Page);
        Assert.AreEqual("CelestialBody", first.SubjectKind);
        Assert.AreEqual(452688, first.SubjectId);
        Assert.AreEqual("Canon", first.Continuity);
        Assert.IsTrue(first.HasSelection);
        Assert.AreEqual(PrivatePrompt.Length, first.PromptChars);
        Assert.AreEqual(1, first.ClientToolsDeclared);
        Assert.IsTrue(first.Authenticated);
        Assert.AreEqual(200, first.StatusCode);
        Assert.AreEqual(CopilotTraceOutcomes.Completed, first.Outcome);
        Assert.IsFalse(first.Blocked);

        CollectionAssert.AreEqual(new[] { "galaxy_map_navigate" }, second.ClientToolCalls.ToArray());
        Assert.IsEmpty(second.ServerToolCalls);
        Assert.AreEqual(1, second.ModelCalls);
        Assert.AreEqual(first.ConversationKey, second.ConversationKey, "both requests belong to one conversation");
        Assert.AreEqual(1, second.TurnIndex);

        // The privacy contract, checked on the exact bytes that would be stored.
        var stored = string.Join("\n", traces.Select(t => t.ToBsonDocument().ToJson()));
        foreach (var secret in new[] { PrivatePrompt, "ZEBRA", PrivateSelection, PrivateArg, PrivateResult, PrivateAnswer, UserId, "Tatooine" })
            Assert.DoesNotContain(secret, stored, $"trace leaked '{secret}'");
        if (host.LastThreadId is { Length: > 0 } threadId)
            Assert.DoesNotContain(threadId, stored, "the raw AG-UI thread id must be hashed");
    }

    [TestMethod]
    public async Task Anonymous_IsRecordedAsAFlagOnly()
    {
        var model = new ScriptedModel(_ => [new TextContent("ok")]);
        await using var host = await TraceHost.StartAsync(model, []);

        await DrainAsync(host.CreateCopilotClient(userId: null), "[CONTINUITY: Both] hello");

        var trace = (await host.Sink.WaitForAsync(1, Ct)).Single();
        Assert.IsFalse(trace.Authenticated);
        Assert.IsNull(trace.Page);
        Assert.AreEqual("Both", trace.Continuity);
        Assert.AreEqual("hello".Length, trace.PromptChars);
        Assert.AreEqual(1, trace.ModelCalls);
    }

    [TestMethod]
    public async Task Disabled_WritesNothing_AndOtherEndpointsAreNeverTraced()
    {
        var model = new ScriptedModel(_ => [new TextContent("ok")]);
        await using (var disabled = await TraceHost.StartAsync(model, [], enabled: false))
        {
            await DrainAsync(disabled.CreateCopilotClient(null), "[CONTINUITY: Both] hello");
            await Task.Delay(150, Ct);
            Assert.IsEmpty(disabled.Sink.Traces);
        }

        await using var host = await TraceHost.StartAsync(model, []);
        await DrainAsync(host.CreateClient("kernel/stream", null), "[CONTINUITY: Both] [PREFER: auto] hello");
        await Task.Delay(150, Ct);
        Assert.IsEmpty(host.Sink.Traces, "/kernel/stream (Ask) is persisted through chat.sessions, not Copilot traces");
    }

    [TestMethod]
    public async Task SinkFailure_NeverBreaksTheTurn()
    {
        var model = new ScriptedModel(_ => [new TextContent("still answered")]);
        await using var host = await TraceHost.StartAsync(model, [], sink: new ThrowingSink());

        var text = await DrainAsync(host.CreateCopilotClient(null), "[CONTINUITY: Both] hello");

        Assert.Contains("still answered", text);
    }

    // ── helpers ──────────────────────────────────────────────────────────────────────────

    static CopilotTraceRequestFacts Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return CopilotTraceRequestFacts.Parse(doc.RootElement);
    }

    async Task<string> DrainAsync(IChatClient client, string message)
    {
        var updates = new List<ChatResponseUpdate>();
        await foreach (var u in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, message)], null, Ct))
            updates.Add(u);
        return updates.ToChatResponse().Text;
    }

    sealed class ThrowingSink : ICopilotTraceSink
    {
        public Task WriteAsync(CopilotTrace trace, CancellationToken ct) => throw new InvalidOperationException("mongo is down");
    }

    sealed class WaitableSink : ICopilotTraceSink
    {
        readonly InMemoryCopilotTraceSink _inner = new();

        public IReadOnlyList<CopilotTrace> Traces => _inner.Traces;

        public Task WriteAsync(CopilotTrace trace, CancellationToken ct) => _inner.WriteAsync(trace, ct);

        /// <summary>Traces are written fire-and-forget after the response ends; poll briefly.</summary>
        public async Task<IReadOnlyList<CopilotTrace>> WaitForAsync(int count, CancellationToken ct)
        {
            for (var i = 0; i < 100 && Traces.Count < count; i++)
                await Task.Delay(20, ct);
            Assert.HasCount(count, Traces);
            return Traces;
        }
    }

    /// <summary>Scripted "model" that reports usage like a real one, so token roll-ups are exercised.</summary>
    sealed class ScriptedModel(Func<IReadOnlyList<ChatMessage>, IEnumerable<AIContent>> script) : IChatClient
    {
        public const string ModelId = "scripted-model";
        public const int InputTokensPerCall = 1000;

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            GetStreamingResponseAsync(messages, options, cancellationToken).ToChatResponseAsync(cancellationToken);

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default
        )
        {
            var contents = script([.. messages]).ToList();
            var id = "msg_" + Guid.NewGuid().ToString("N")[..8];
            foreach (var content in contents)
            {
                await Task.Yield();
                yield return new ChatResponseUpdate(ChatRole.Assistant, [content])
                {
                    MessageId = id,
                    ModelId = ModelId,
                    FinishReason = content is FunctionCallContent ? ChatFinishReason.ToolCalls : ChatFinishReason.Stop,
                };
            }
            yield return new ChatResponseUpdate(ChatRole.Assistant, [new UsageContent(new UsageDetails { InputTokenCount = InputTokensPerCall, OutputTokenCount = 10 })])
            {
                MessageId = id,
                ModelId = ModelId,
            };
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceKey is null && serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("scripted", null, ModelId)
            : serviceKey is null && serviceType.IsInstanceOfType(this) ? this
            : null;

        public void Dispose() { }
    }

    /// <summary>In-process AG-UI server with the production middleware order: envelope parser → trace recorder → agent.</summary>
    sealed class TraceHost : IAsyncDisposable
    {
        readonly WebApplication _app;

        TraceHost(WebApplication app, WaitableSink sink)
        {
            _app = app;
            Sink = sink;
        }

        public WaitableSink Sink { get; }
        public string? LastThreadId { get; private set; }

        public static async Task<TraceHost> StartAsync(IChatClient model, IList<AITool> serverTools, bool enabled = true, ICopilotTraceSink? sink = null)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders();
            builder.Services.AddAGUIServer();
            builder.Services.AddScoped<CurrentRequestContext>();
            builder.Services.AddSingleton(Options.Create(new SettingsOptions { CopilotTracesEnabled = enabled }));
            var waitable = new WaitableSink();
            builder.Services.AddSingleton(sink ?? waitable);

            // Same layering as CopilotAgent: function invocation above the telemetry-emitting client.
            var chatClient = new ChatClientBuilder(model)
                .UseFunctionInvocation(configure: c => c.AllowConcurrentInvocation = true)
                .UseOpenTelemetry(configure: t => t.EnableSensitiveData = true)
                .Build();
            AIAgent agent = chatClient.AsAIAgent(
                new ChatClientAgentOptions
                {
                    ChatOptions = new ChatOptions { Instructions = "test", Tools = serverTools },
                    UseProvidedChatClientAsIs = true,
                }
            );

            var app = builder.Build();
            var host = new TraceHost(app, waitable);
            app.Use(AguiEnvelopeParserMiddleware.InvokeAsync);
            app.Use(
                async (ctx, next) =>
                {
                    if (ctx.Request.Method == "POST")
                    {
                        ctx.Request.EnableBuffering();
                        using var doc = await JsonDocument.ParseAsync(ctx.Request.Body, default, ctx.RequestAborted);
                        if (doc.RootElement.TryGetProperty("threadId", out var t) && t.ValueKind == JsonValueKind.String)
                            host.LastThreadId = t.GetString();
                        ctx.Request.Body.Position = 0;
                    }
                    await next(ctx);
                }
            );
            app.Use(CopilotTraceMiddleware.InvokeAsync);
            app.MapAGUIServer("/kernel/stream", agent);
            app.MapAGUIServer("/copilot/stream", agent);
            await app.StartAsync();
            return host;
        }

        public IChatClient CreateCopilotClient(string? userId) => CreateClient("copilot/stream", userId);

        public IChatClient CreateClient(string endpoint, string? userId)
        {
            var http = _app.GetTestServer().CreateClient();
            if (userId is not null)
                http.DefaultRequestHeaders.Add("X-User-Id", userId);
            return new AGUIChatClient(new AGUIChatClientOptions(http, endpoint));
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
