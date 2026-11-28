using System.Collections.Concurrent;
using System.Net;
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
using Microsoft.Extensions.Logging.Abstractions;
using StarWarsData.Frontend.Services;
using StarWarsData.Models.Entities;
using StarWarsData.Services;
using StarWarsData.Services.AI.RequestContext;

namespace StarWarsData.Tests.Unit;

/// <summary>
/// Wire-contract tests between the AGUI server hosting
/// (<c>Microsoft.Agents.AI.Hosting.AGUI.AspNetCore</c> → <c>MapAGUIServer</c>) and the
/// official <c>AGUI.Client.AGUIChatClient</c> the Frontend uses. Everything runs
/// in-process: TestServer + scripted fake <see cref="IChatClient"/> as the "model".
///
/// Guards the breakages recorded in specs/041 (string tool results throwing
/// JsonException on the client; second-turn failures when history carried
/// reasoning content after a client/server version skew) and the server-side
/// pieces that depend on the wire shape (<see cref="AguiEnvelopeParserMiddleware"/>,
/// <see cref="ClientToolBridgeMiddleware"/>, Frontend <see cref="RateLimitMessageHandler"/>).
/// </summary>
[TestClass]
[TestCategory(TestTiers.Unit)]
public class AguiWireContractTests
{
    const string Endpoint = "kernel/stream";

    public TestContext TestContext { get; set; } = null!;

    CancellationToken Ct => TestContext.CancellationToken;

    // ---------------------------------------------------------------------
    // 1. Request body shape → AguiEnvelopeParserMiddleware
    // ---------------------------------------------------------------------

    [TestMethod]
    public async Task UserMessageContent_IsJsonString_EnvelopeParserPopulatesRequestContext()
    {
        var model = new ScriptedChatClient((_, _, _) => Text("ack"));
        await using var host = await AguiTestHost.StartAsync(model);

        var client = host.CreateAguiClient();
        var messages = new List<ChatMessage> { new(ChatRole.User, "[CONTINUITY:Canon][PAGE:galaxy-map][SUBJECT:Tatooine #4321] What is this?") };

        var response = await CollectAsync(client, messages, null, Ct);

        Assert.Contains("ack", response.Text);

        // Body shape: last user message content is a JSON string (what the parser requires).
        Assert.IsNotNull(host.LastRequestBody, "server never captured a request body");
        using (var doc = JsonDocument.Parse(host.LastRequestBody))
        {
            var msgs = doc.RootElement.GetProperty("messages");
            var lastUser = msgs.EnumerateArray().Last(m => m.GetProperty("role").GetString() == "user");
            Assert.AreEqual(JsonValueKind.String, lastUser.GetProperty("content").ValueKind, $"user content wire kind; body: {host.LastRequestBody}");
        }

        // Middleware side effect observed inside the request scope.
        var ctx = host.LastRequestContext;
        Assert.IsNotNull(ctx);
        Assert.AreEqual(Continuity.Canon, ctx.Continuity);
        Assert.AreEqual("galaxy-map", ctx.Page);
        Assert.AreEqual(4321, ctx.SubjectId);

        // The re-buffered body still reached the agent intact.
        var seen = model.Calls.Single().Last(m => m.Role == ChatRole.User).Text;
        Assert.Contains("[SUBJECT:Tatooine #4321]", seen);
    }

    // ---------------------------------------------------------------------
    // 2. Server tool returning plain non-JSON string
    // ---------------------------------------------------------------------

    [TestMethod]
    public async Task ServerTool_PlainStringResult_StreamsWithoutThrowing_AndTextFollows()
    {
        var serverTool = AIFunctionFactory.Create(() => "Tatooine is a desert planet (not JSON).", "lookup_planet", "Look up a planet.");

        var model = new ScriptedChatClient(
            (call, msgs, _) =>
                call switch
                {
                    0 => Call("call_srv_1", "lookup_planet"),
                    _ => Text($"Done: {msgs.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single().Result}"),
                }
        );
        await using var host = await AguiTestHost.StartAsync(model, serverTools: [serverTool]);

        var response = await CollectAsync(host.CreateAguiClient(), [new(ChatRole.User, "Tell me about Tatooine")], null, Ct);

        Assert.AreEqual(2, model.Calls.Count, "server FIC should have invoked the tool and re-called the model");
        Assert.Contains("Done: Tatooine is a desert planet (not JSON).", response.Text);

        // The tool call + result should be visible to the client (breadcrumbs depend on it).
        var contents = response.Messages.SelectMany(m => m.Contents).ToList();
        Assert.IsTrue(contents.OfType<FunctionCallContent>().Any(f => f.Name == "lookup_planet"), "client never saw the server FCC");
        var frc = contents.OfType<FunctionResultContent>().SingleOrDefault(f => f.CallId == "call_srv_1");
        Assert.IsNotNull(frc, "client never saw the server FRC");
        // Wire contract (AGUI.Client 1.0.1): TOOL_CALL_RESULT content surfaces as a System.String
        // holding the raw JSON text — a plain string tool result arrives JSON-quoted. Ask.razor's
        // SerializeFunctionResult (`string s => s`) and the render_* descriptor parsing rely on this.
        Assert.IsInstanceOfType<string>(frc.Result);
        Assert.AreEqual("Tatooine is a desert planet (not JSON).", DecodeJsonText(frc.Result));
    }

    // ---------------------------------------------------------------------
    // 3. Frontend (client-side) tool round trip through ClientToolBridge
    // ---------------------------------------------------------------------

    [TestMethod]
    public async Task FrontendTool_RoundTrip_ClientExecutesLocally_ServerSeesResult()
    {
        var invokedWith = new ConcurrentBag<string>();
        var clientTool = AIFunctionFactory.Create(
            (string nodeId) =>
            {
                invokedWith.Add(nodeId);
                return $"highlighted {nodeId}";
            },
            "kg_highlight_node",
            "Highlight a node on the page."
        );

        var model = new ScriptedChatClient(
            (call, msgs, opts) =>
            {
                var frc = msgs.SelectMany(m => m.Contents).OfType<FunctionResultContent>().FirstOrDefault(f => f.CallId == "call_cli_1");
                if (frc is null)
                {
                    // Server must advertise the client tool to the model.
                    Assert.IsTrue(opts?.Tools?.Any(t => t.Name == "kg_highlight_node") == true, "client tool not advertised to model");
                    return Call("call_cli_1", "kg_highlight_node", new Dictionary<string, object?> { ["nodeId"] = "n-42" });
                }
                return Text($"All set ({DecodeJsonText(frc.Result)}).");
            }
        );
        await using var host = await AguiTestHost.StartAsync(model, useClientToolBridge: true);

        // Mirrors CopilotSidebar: AGUIChatClient wrapped with UseFunctionInvocation, tools per turn.
        var client = host.CreateAguiClient().AsBuilder().UseFunctionInvocation().Build();
        var options = new ChatOptions { Tools = [clientTool] };

        var response = await CollectAsync(client, [new(ChatRole.User, "Highlight node 42")], options, Ct);

        CollectionAssert.AreEqual(new[] { "n-42" }, invokedWith.ToArray(), "client tool should run exactly once, locally");
        Assert.AreEqual(2, model.Calls.Count, "expected one model call per POST");
        Assert.AreEqual(2, host.RequestCount, "expected two AGUI POSTs (initial + tool result)");

        var secondCallFrc = model.Calls[1].SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single(f => f.CallId == "call_cli_1");
        // Client serialises the local AIFunction's return value to JSON; server hands the model the
        // JSON text as a string (so a string result reaches the model JSON-quoted).
        Assert.AreEqual("highlighted n-42", DecodeJsonText(secondCallFrc.Result));
        Assert.IsFalse(
            model.Calls[1].SelectMany(m => m.Contents).OfType<FunctionResultContent>().Any(f => ResultAsString(f.Result).Contains(ClientToolBridgeMiddleware.Sentinel)),
            "bridge sentinel leaked into history"
        );

        Assert.Contains("All set (highlighted n-42).", response.Text);
        Assert.IsFalse(
            response.Messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Any(f => ResultAsString(f.Result).Contains(ClientToolBridgeMiddleware.Sentinel)),
            "bridge sentinel leaked to client"
        );
    }

    // ---------------------------------------------------------------------
    // 4. Second turn with reasoning + tool call/result in history
    // ---------------------------------------------------------------------

    [TestMethod]
    public async Task SecondTurn_HistoryWithReasoningAndToolCalls_DoesNotFail()
    {
        var serverTool = AIFunctionFactory.Create(() => "plain result", "lookup_planet", "Look up a planet.");

        var model = new ScriptedChatClient(
            (call, _, _) =>
                call switch
                {
                    0 => [Update(new TextReasoningContent("thinking about planets...")), .. Call("call_srv_1", "lookup_planet")],
                    1 => [Update(new TextReasoningContent("summarising")), .. Text("Turn one answer.")],
                    _ => Text("Turn two answer."),
                }
        );
        await using var host = await AguiTestHost.StartAsync(model, serverTools: [serverTool], useClientToolBridge: true);

        var client = host.CreateAguiClient();
        var history = new List<ChatMessage> { new(ChatRole.User, "[CONTINUITY:Canon] Tell me about Tatooine") };

        var turn1 = await CollectAsync(client, history, null, Ct);
        Assert.Contains("Turn one answer.", turn1.Text);

        // Same as Ask.razor / CopilotSidebar: append ToChatResponse() messages verbatim.
        history.AddRange(turn1.Messages);
        var h1Contents = history.SelectMany(m => m.Contents).ToList();
        Assert.IsTrue(h1Contents.OfType<FunctionCallContent>().Any(), "turn-1 history should carry the tool call");

        // Also force a reasoning item into history in case the client didn't surface one,
        // so this test always exercises the "reasoning in history" path from specs/041.
        if (!h1Contents.OfType<TextReasoningContent>().Any())
            history.Insert(history.Count - 1, new ChatMessage(ChatRole.Assistant, [new TextReasoningContent("synthetic reasoning")]));

        history.Add(new ChatMessage(ChatRole.User, "[CONTINUITY:Canon] And its moons?"));

        var turn2 = await CollectAsync(client, history, null, Ct);
        Assert.Contains("Turn two answer.", turn2.Text);
        Assert.AreEqual(3, model.Calls.Count);

        // The prior tool call/result pair must reach the model paired (OpenAI 400s otherwise).
        var turn2Contents = model.Calls[2].SelectMany(m => m.Contents).ToList();
        var fccIds = turn2Contents.OfType<FunctionCallContent>().Select(f => f.CallId).ToHashSet();
        var frcIds = turn2Contents.OfType<FunctionResultContent>().Select(f => f.CallId).ToHashSet();
        Assert.IsTrue(fccIds.SetEquals(frcIds), $"unpaired tool calls in turn-2 history: FCC=[{string.Join(",", fccIds)}] FRC=[{string.Join(",", frcIds)}]");
        Assert.Contains("call_srv_1", fccIds);

        // Re-posting history must not re-encode tool results (no escalating JSON quoting per turn).
        var replayed = turn2Contents.OfType<FunctionResultContent>().Single(f => f.CallId == "call_srv_1");
        Assert.AreEqual("plain result", DecodeJsonText(replayed.Result));

        // Reasoning is not part of the AGUI message schema: the client drops it on re-post and
        // the server materialises those messages as empty assistant turns. Ensure no reasoning
        // text leaks into the model's input as visible assistant text.
        Assert.IsFalse(model.Calls[2].Any(m => m.Text.Contains("thinking about planets") || m.Text.Contains("summarising")), "reasoning text leaked into replayed history");
    }

    // ---------------------------------------------------------------------
    // 5. 429 → RateLimitedException via the Frontend handler
    // ---------------------------------------------------------------------

    [TestMethod]
    public async Task RateLimited429_SurfacesAsRateLimitedException()
    {
        var model = new ScriptedChatClient((_, _, _) => Text("should not be reached"));
        await using var host = await AguiTestHost.StartAsync(model, rateLimit: true);

        var client = host.CreateAguiClient(new RateLimitMessageHandler());

        var ex = await Assert.ThrowsAsync<RateLimitedException>(async () => await CollectAsync(client, [new(ChatRole.User, "hi")], null, Ct));

        Assert.AreEqual(HttpStatusCode.TooManyRequests, ex.StatusCode);
        Assert.AreEqual(10, ex.Limit);
        Assert.IsFalse(ex.IsAuthenticated);
        Assert.AreEqual(1234, ex.RetryAfterSeconds);
        Assert.IsEmpty(model.Calls);
    }

    // =====================================================================
    // Helpers
    // =====================================================================

    static async Task<ChatResponse> CollectAsync(IChatClient client, IEnumerable<ChatMessage> messages, ChatOptions? options, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(30));
        var updates = new List<ChatResponseUpdate>();
        await foreach (var u in client.GetStreamingResponseAsync(messages, options, cts.Token))
            updates.Add(u);
        return updates.ToChatResponse();
    }

    static string ResultAsString(object? result) =>
        result switch
        {
            null => "",
            string s => s,
            JsonElement je when je.ValueKind == JsonValueKind.String => je.GetString() ?? "",
            JsonElement je => je.GetRawText(),
            _ => result.ToString() ?? "",
        };

    /// <summary>Tool results cross the AGUI wire as JSON text; decode a JSON string literal back to its value.</summary>
    static string DecodeJsonText(object? result)
    {
        var raw = ResultAsString(result);
        try
        {
            using var doc = JsonDocument.Parse(raw);
            return doc.RootElement.ValueKind == JsonValueKind.String ? doc.RootElement.GetString()! : doc.RootElement.GetRawText();
        }
        catch (JsonException)
        {
            return raw;
        }
    }

    static ChatResponseUpdate Update(AIContent content) => new(ChatRole.Assistant, [content]) { MessageId = "msg_" + Guid.NewGuid().ToString("N")[..8] };

    static List<ChatResponseUpdate> Text(string text)
    {
        var id = "msg_" + Guid.NewGuid().ToString("N")[..8];
        // Stream in two deltas, like a real model.
        var mid = text.Length / 2;
        return [new(ChatRole.Assistant, text[..mid]) { MessageId = id }, new(ChatRole.Assistant, text[mid..]) { MessageId = id, FinishReason = ChatFinishReason.Stop }];
    }

    static List<ChatResponseUpdate> Call(string callId, string name, IDictionary<string, object?>? args = null) =>
        [
            new(ChatRole.Assistant, [new FunctionCallContent(callId, name, args ?? new Dictionary<string, object?>())])
            {
                MessageId = "msg_" + Guid.NewGuid().ToString("N")[..8],
                FinishReason = ChatFinishReason.ToolCalls,
            },
        ];

    /// <summary>Scripted "model": each call returns updates chosen by (callIndex, messages, options); records every call's messages.</summary>
    sealed class ScriptedChatClient(Func<int, IReadOnlyList<ChatMessage>, ChatOptions?, IEnumerable<ChatResponseUpdate>> script) : IChatClient
    {
        readonly Lock _gate = new();
        public List<IReadOnlyList<ChatMessage>> Calls { get; } = [];

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            GetStreamingResponseAsync(messages, options, cancellationToken).ToChatResponseAsync(cancellationToken);

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default
        )
        {
            var snapshot = messages.Select(m => m.Clone()).ToList();
            int idx;
            lock (_gate)
            {
                idx = Calls.Count;
                Calls.Add(snapshot);
            }
            foreach (var u in script(idx, snapshot, options))
            {
                cancellationToken.ThrowIfCancellationRequested();
                await Task.Yield();
                yield return u;
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

        public void Dispose() { }
    }

    /// <summary>In-process AGUI server mirroring ApiService/Program.cs wiring for /kernel/stream.</summary>
    sealed class AguiTestHost : IAsyncDisposable
    {
        readonly WebApplication _app;
        int _requestCount;

        AguiTestHost(WebApplication app) => _app = app;

        public string? LastRequestBody { get; private set; }
        public CurrentRequestContext? LastRequestContext { get; private set; }
        public int RequestCount => _requestCount;

        public static async Task<AguiTestHost> StartAsync(IChatClient model, IList<AITool>? serverTools = null, bool useClientToolBridge = false, bool rateLimit = false)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders();
            builder.Services.AddAGUIServer();
            builder.Services.AddScoped<CurrentRequestContext>();

            // Same shape as CopilotAgent/AskAIAgent: FIC (concurrent) → ChatClientAgent(as-is) → bridge outermost.
            var chatClient = new ChatClientBuilder(model).UseFunctionInvocation(configure: c => c.AllowConcurrentInvocation = true).Build();
            AIAgent agent = chatClient.AsAIAgent(
                new ChatClientAgentOptions
                {
                    ChatOptions = new ChatOptions { Instructions = "test", Tools = serverTools ?? [] },
                    UseProvidedChatClientAsIs = true,
                }
            );
            if (useClientToolBridge)
                agent = agent.AsBuilder().UseClientToolBridge(NullLogger.Instance).Build();

            var app = builder.Build();
            var host = new AguiTestHost(app);

            // Capture raw body (buffered so downstream readers still see it).
            app.Use(
                async (ctx, next) =>
                {
                    if (ctx.Request.Method == "POST")
                    {
                        Interlocked.Increment(ref host._requestCount);
                        ctx.Request.EnableBuffering();
                        using var reader = new StreamReader(ctx.Request.Body, leaveOpen: true);
                        host.LastRequestBody = await reader.ReadToEndAsync(ctx.RequestAborted);
                        ctx.Request.Body.Position = 0;
                    }
                    await next(ctx);
                }
            );
            app.Use(AguiEnvelopeParserMiddleware.InvokeAsync);
            app.Use(
                async (ctx, next) =>
                {
                    if (ctx.Request.Method == "POST")
                    {
                        var rc = ctx.RequestServices.GetRequiredService<CurrentRequestContext>();
                        host.LastRequestContext = new CurrentRequestContext
                        {
                            Continuity = rc.Continuity,
                            Realm = rc.Realm,
                            Page = rc.Page,
                            SubjectId = rc.SubjectId,
                        };
                    }
                    if (rateLimit && AguiEnvelopeParserMiddleware.IsAguiPost(ctx))
                    {
                        // Same response shape as ApiService/Program.cs rate-limit middleware.
                        ctx.Response.StatusCode = 429;
                        ctx.Response.Headers["Retry-After"] = "1234";
                        await ctx.Response.WriteAsJsonAsync(
                            new
                            {
                                error = "Rate limit exceeded",
                                limit = 10,
                                isAuthenticated = false,
                                retryAfterSeconds = 1234,
                            }
                        );
                        return;
                    }
                    await next(ctx);
                }
            );

            app.MapAGUIServer("/" + Endpoint, agent);
            await app.StartAsync();
            return host;
        }

        public IChatClient CreateAguiClient(DelegatingHandler? handler = null)
        {
            var server = _app.GetTestServer();
            HttpClient http;
            if (handler is null)
            {
                http = server.CreateClient();
            }
            else
            {
                handler.InnerHandler = server.CreateHandler();
                http = new HttpClient(handler) { BaseAddress = server.BaseAddress };
            }
            return new AGUIChatClient(new AGUIChatClientOptions(http, Endpoint));
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
