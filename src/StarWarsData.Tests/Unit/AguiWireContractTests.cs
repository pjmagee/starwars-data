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
using StarWarsData.Services.AI;
using StarWarsData.Services.AI.Agents;
using StarWarsData.Services.AI.Guardrails;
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
/// Frontend <see cref="RateLimitMessageHandler"/>), plus the upstream mixed server/client
/// tool invocation that replaced our former ClientToolBridgeMiddleware (scenario 3b).
///
/// The test host runs the agent pre/post hooks and output guardrails (ADR-014) on EVERY
/// scenario, as production does, so the older scenarios double as "guardrails do not disturb
/// the wire" regressions; section 7 covers what the guardrails themselves put on the wire.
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
    // 3. Frontend (client-side) tool round trip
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
        await using var host = await AguiTestHost.StartAsync(model);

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
        Assert.AreEqual(1, model.Calls[1].SelectMany(m => m.Contents).OfType<FunctionResultContent>().Count(), "only the browser's real result should reach the model");

        Assert.Contains("All set (highlighted n-42).", response.Text);
        Assert.AreEqual(1, response.Messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Count(f => f.CallId == "call_cli_1"), "client should see only its own local result");
    }

    // ---------------------------------------------------------------------
    // 3b. Server tool + client tool in the SAME model iteration (the
    //     "orphan FCC" bug: FunctionInvokingChatClient alone still stops on a
    //     declaration-only tool without invoking siblings (verified through
    //     M.E.AI 11.0.1). AGUI.Server 1.0.1 fixes it by wrapping client tools in
    //     ApprovalRequiredAIFunction; our ClientToolBridgeMiddleware was removed.
    // ---------------------------------------------------------------------

    [TestMethod]
    [DataRow(true, DisplayName = "one FCC per update (OpenAI adapter shape)")]
    [DataRow(false, DisplayName = "both FCCs in one update")]
    public async Task MixedServerAndClientToolCalls_SameIteration_AllCallsPaired(bool separateUpdates)
    {
        var serverInvocations = 0;
        var serverTool = AIFunctionFactory.Create(
            () =>
            {
                Interlocked.Increment(ref serverInvocations);
                return "Tatooine: pageId 123";
            },
            "keyword_search",
            "Search."
        );
        var clientInvocations = 0;
        var clientTool = AIFunctionFactory.Create(
            (int pageId) =>
            {
                Interlocked.Increment(ref clientInvocations);
                return $"navigated {pageId}";
            },
            "galaxy_map_navigate",
            "Navigate the map."
        );

        var model = new ScriptedChatClient(
            (call, msgs, _) =>
            {
                var all = msgs.SelectMany(m => m.Contents).ToList();
                var hasCli = all.OfType<FunctionResultContent>().Any(f => f.CallId == "call_cli");
                if (call == 0)
                {
                    var srv = new FunctionCallContent("call_srv", "keyword_search", new Dictionary<string, object?>());
                    var cli = new FunctionCallContent("call_cli", "galaxy_map_navigate", new Dictionary<string, object?> { ["pageId"] = 123 });
                    var id = "msg_" + Guid.NewGuid().ToString("N")[..8];
                    return separateUpdates
                        ? [new(ChatRole.Assistant, [srv]) { MessageId = id }, new(ChatRole.Assistant, [cli]) { MessageId = id, FinishReason = ChatFinishReason.ToolCalls }]
                        : [new(ChatRole.Assistant, [srv, cli]) { MessageId = id, FinishReason = ChatFinishReason.ToolCalls }];
                }
                return hasCli ? Text("Done.") : Text("waiting for client tool");
            }
        );
        await using var host = await AguiTestHost.StartAsync(model, serverTools: [serverTool]);

        var client = host.CreateAguiClient().AsBuilder().UseFunctionInvocation().Build();
        var response = await CollectAsync(client, [new(ChatRole.User, "take me to Tatooine")], new ChatOptions { Tools = [clientTool] }, Ct);

        Assert.AreEqual(1, serverInvocations, "server tool must run exactly once on the server");
        Assert.AreEqual(1, clientInvocations, "client tool must run exactly once in the browser");
        Assert.Contains("Done.", response.Text);

        // Every model call must see a fully paired history (OpenAI 400s on an orphan FCC:
        // "No tool output found for function call call_X").
        for (var i = 0; i < model.Calls.Count; i++)
        {
            var contents = model.Calls[i].SelectMany(m => m.Contents).ToList();
            var fcc = contents.OfType<FunctionCallContent>().Select(f => f.CallId).ToHashSet();
            var frc = contents.OfType<FunctionResultContent>().Select(f => f.CallId).ToHashSet();
            Assert.IsTrue(fcc.SetEquals(frc), $"model call {i} saw unpaired tool calls: FCC=[{string.Join(",", fcc)}] FRC=[{string.Join(",", frc)}]");
        }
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
        await using var host = await AguiTestHost.StartAsync(model, serverTools: [serverTool]);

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

    // ---------------------------------------------------------------------
    // 6. "Think harder" — [EFFORT: high] envelope → ChatOptions.Reasoning (ADR-012)
    // ---------------------------------------------------------------------

    [TestMethod]
    [DataRow(true, DisplayName = "authenticated → high reasoning effort")]
    [DataRow(false, DisplayName = "anonymous → tag ignored, default effort")]
    public async Task EffortTag_ReachesModelAsReasoningEffort_OnlyWhenAuthenticated(bool authenticated)
    {
        var model = new ScriptedChatClient((_, _, _) => Text("ack"));
        await using var host = await AguiTestHost.StartAsync(model);

        var client = host.CreateAguiClient(authenticated ? new UserIdHandler("user-42") : null);
        var messages = new List<ChatMessage> { new(ChatRole.User, "[CONTINUITY: Canon] [PREFER: auto] [EFFORT: high] Who trained Anakin?") };

        var response = await CollectAsync(client, messages, null, Ct);

        Assert.Contains("ack", response.Text);
        // The parser pins the (untrusted) request regardless of auth; CONTINUITY still parses alongside it.
        Assert.AreEqual("high", host.LastRequestContext?.ReasoningEffort);
        Assert.AreEqual(Continuity.Canon, host.LastRequestContext?.Continuity);

        var opts = model.Options.Single();
        if (authenticated)
            Assert.AreEqual(ReasoningEffort.High, opts?.Reasoning?.Effort);
        else
            // Surface default (Settings.AskReasoningEffort = "none") is sent explicitly — ADR-012 amendment.
            Assert.AreEqual(ReasoningEffort.None, opts?.Reasoning?.Effort, "anonymous request must not raise effort");

        // The control tag never reaches the model; the rest of the envelope does.
        var seen = model.Calls.Single().Last(m => m.Role == ChatRole.User).Text;
        Assert.DoesNotContain("[EFFORT:", seen);
        Assert.Contains("[CONTINUITY: Canon]", seen);
    }

    [TestMethod]
    public async Task EffortTag_AppliesToEveryToolLoopIteration_AndSecondTurnWithoutTagIsDefault()
    {
        var serverTool = AIFunctionFactory.Create(() => "pageId 1", "keyword_search", "Search.");
        var model = new ScriptedChatClient(
            (call, _, _) =>
                call switch
                {
                    0 => Call("call_1", "keyword_search"),
                    _ => Text("done"),
                }
        );
        await using var host = await AguiTestHost.StartAsync(model, serverTools: [serverTool]);
        var client = host.CreateAguiClient(new UserIdHandler("user-42"));

        var history = new List<ChatMessage> { new(ChatRole.User, "[CONTINUITY: Canon] [EFFORT: high] Who is Yoda?") };
        var first = await CollectAsync(client, history, null, Ct);
        Assert.HasCount(2, model.Options);
        Assert.IsTrue(model.Options.All(o => o?.Reasoning?.Effort == ReasoningEffort.High), "both FIC iterations carry high effort");

        // Turn 2 without the tag: history still holds the turn-1 tagged message, but only the
        // LATEST user message decides — effort falls back to the default.
        history.AddRange(first.Messages);
        history.Add(new ChatMessage(ChatRole.User, "[CONTINUITY: Canon] And his species?"));
        await CollectAsync(client, history, null, Ct);

        Assert.AreEqual(ReasoningEffort.None, model.Options[^1]?.Reasoning?.Effort, "falls back to the surface default (none, sent)");
        Assert.IsFalse(model.Calls[^1].Any(m => m.Text.Contains("[EFFORT:")), "tag stripped from replayed history too");
    }

    [TestMethod]
    public async Task ThinkHarder_ReasoningSummary_StreamsToClientAsTextReasoningContent()
    {
        var serverTool = AIFunctionFactory.Create(() => "pageId 1", "keyword_search", "Search.");
        var model = new ScriptedChatClient(
            (call, _, opts) =>
                call switch
                {
                    // Only emit a summary when the server asked for one (elevated request).
                    0 =>
                    [
                        .. opts?.Reasoning?.Output == ReasoningOutput.Summary ? [Update(new TextReasoningContent("**Planning** I will search for Yoda first."))] : Array.Empty<ChatResponseUpdate>(),
                        .. Call("call_1", "keyword_search"),
                    ],
                    _ => [Update(new TextReasoningContent("**Answering** Combining the search results.")), .. Text("Yoda is a Jedi Master.")],
                }
        );
        await using var host = await AguiTestHost.StartAsync(model, serverTools: [serverTool]);
        var client = host.CreateAguiClient(new UserIdHandler("user-42"));

        var updates = new List<ChatResponseUpdate>();
        await foreach (var u in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "[CONTINUITY: Canon] [EFFORT: high] Who is Yoda?")], null, Ct))
            updates.Add(u);

        Assert.IsTrue(model.Options.All(o => o?.Reasoning?.Output == ReasoningOutput.Summary), "every FIC iteration asks for a reasoning summary");
        var reasoning = string.Concat(updates.SelectMany(u => u.Contents).OfType<TextReasoningContent>().Select(r => r.Text));
        StringAssert.Contains(reasoning, "I will search for Yoda first.");
        StringAssert.Contains(reasoning, "Combining the search results.");
        Assert.Contains("Yoda is a Jedi Master.", updates.ToChatResponse().Text);
        Assert.DoesNotContain("Combining", updates.ToChatResponse().Text, "summary must not leak into the answer text");
    }

    // ---------------------------------------------------------------------
    // 7. Agent hooks + output guardrails over the real AG-UI stream (ADR-014)
    // ---------------------------------------------------------------------

    const string LeakedToolCall = """{"tool_uses":[{"recipient_name":"functions.keyword_search","parameters":{"query":"Leia Organa"}}]}""";

    [TestMethod]
    public async Task Guardrail_LeakedToolCallText_NeverReachesTheClient_InAnyDelta_AndRetryRecovers()
    {
        var serverTool = AIFunctionFactory.Create((string query) => new[] { new { pageId = 99, name = "Leia Organa" } }, "keyword_search", "Search.");
        var model = new ScriptedChatClient(
            (call, _, _) =>
                call switch
                {
                    0 => TextDeltas("Oh my! One moment, sir.\n" + LeakedToolCall, pieces: 14),
                    1 => Call("call_1", "keyword_search", new Dictionary<string, object?> { ["query"] = "Leia Organa" }),
                    _ => TextDeltas("[Leia Organa](/graph-explorer/99) was a princess of Alderaan.", pieces: 7),
                }
        );
        await using var host = await AguiTestHost.StartAsync(model, serverTools: [serverTool]);

        // Inspect every text delta as the browser receives it — AG-UI text cannot be unsent.
        var seenSoFar = new System.Text.StringBuilder();
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in host.CreateAguiClient().GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "[CONTINUITY: Canon] Who is Leia?")], null, Ct))
        {
            updates.Add(update);
            foreach (var text in update.Contents.OfType<TextContent>())
            {
                seenSoFar.Append(text.Text);
                Assert.DoesNotContain("tool_uses", seenSoFar.ToString(), "protocol text was streamed to the client");
                Assert.DoesNotContain("recipient_name", seenSoFar.ToString());
            }
        }

        var response = updates.ToChatResponse();
        Assert.Contains("Oh my! One moment, sir.", response.Text);
        Assert.Contains("[Leia Organa](/graph-explorer/99) was a princess of Alderaan.", response.Text);
        Assert.AreEqual(3, model.Calls.Count, "leak → one corrective retry (tool call) → answer");
        Assert.IsTrue(response.Messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Any(f => f.CallId == "call_1"), "the retried tool call ran and reached the client");

        // The client's history (what it will re-post next turn) holds no protocol text either.
        Assert.IsFalse(response.Messages.Any(m => m.Text.Contains("tool_uses")));
    }

    [TestMethod]
    public async Task Guardrail_UnverifiedLink_IsStrippedBeforeAnyDeltaCarriesIt()
    {
        var serverTool = AIFunctionFactory.Create((string query) => new[] { new { pageId = 452390, name = "Anakin Skywalker" } }, "keyword_search", "Search.");
        var model = new ScriptedChatClient(
            (call, _, _) =>
                call == 0
                    ? Call("call_1", "keyword_search", new Dictionary<string, object?> { ["query"] = "Anakin" })
                    : TextDeltas("[Anakin Skywalker](/graph-explorer/452390) fought [Count Dooku](/graph-explorer/31337) — see [more](https://evil.example/x).", pieces: 23)
        );
        await using var host = await AguiTestHost.StartAsync(model, serverTools: [serverTool]);

        var seenSoFar = new System.Text.StringBuilder();
        await foreach (var update in host.CreateAguiClient().GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "[CONTINUITY: Canon] Anakin?")], null, Ct))
        {
            foreach (var text in update.Contents.OfType<TextContent>())
            {
                seenSoFar.Append(text.Text);
                Assert.DoesNotContain("31337", seenSoFar.ToString(), "an unverified pageId was streamed");
                Assert.DoesNotContain("evil.example", seenSoFar.ToString(), "an unverified external link was streamed");
            }
        }

        Assert.AreEqual("[Anakin Skywalker](/graph-explorer/452390) fought Count Dooku — see more.", seenSoFar.ToString());
    }

    [TestMethod]
    public async Task Guardrail_RenderExpected_FollowUpRender_CrossesTheWireAsOneCleanTurn_AndHistoryReplays()
    {
        var search = AIFunctionFactory.Create((string query) => new[] { new { pageId = 100, name = "Yoda" } }, "search_entities", "Search.");
        var pages = AIFunctionFactory.Create((string name) => new[] { new { id = 100, name = "Yoda" } }, ToolNames.DataExplorer.SearchPages, "Raw pages.");
        var render = new ComponentToolkit().AsAIFunctions(JsonSerializerOptions.Web).Single(t => t.Name == ToolNames.Component.RenderMarkdown);
        var model = new ScriptedChatClient(
            (call, _, opts) =>
                call switch
                {
                    0 =>
                    [
                        new(ChatRole.Assistant, [new FunctionCallContent("call_s", "search_entities", new Dictionary<string, object?> { ["query"] = "Yoda" })]) { MessageId = "msg_tools" },
                        new(ChatRole.Assistant, [new FunctionCallContent("call_p", ToolNames.DataExplorer.SearchPages, new Dictionary<string, object?> { ["name"] = "Yoda" })])
                        {
                            MessageId = "msg_tools",
                            FinishReason = ChatFinishReason.ToolCalls,
                        },
                    ],
                    1 => TextDeltas("Yoda was a Jedi Master.", pieces: 4), // plain text; the Ask page expects a render
                    2 => Call(
                        "call_r",
                        ToolNames.Component.RenderMarkdown,
                        new Dictionary<string, object?>
                        {
                            ["title"] = "Yoda",
                            ["sections"] = JsonSerializer.SerializeToElement(
                                new[] { new { heading = "Yoda", content = "[Yoda](/knowledge-graph/nodes/100) was a Jedi Master, unlike [Nobody](/knowledge-graph/nodes/555)." } }
                            ),
                            ["references"] = JsonSerializer.SerializeToElement(new[] { 100, 555 }),
                        }
                    ),
                    _ => Text("Turn two."),
                }
        );
        await using var host = await AguiTestHost.StartAsync(model, serverTools: [search, pages, render], guardrails: AgentGuardrailOptions.Ask);
        var client = host.CreateAguiClient();
        var history = new List<ChatMessage> { new(ChatRole.User, "[CONTINUITY: Both] [PREFER: markdown] Who is Yoda?") };

        var turn1 = await CollectAsync(client, history, null, Ct);

        Assert.AreEqual(3, model.Calls.Count, "tools, plain answer, one follow-up; the render terminates the loop");
        Assert.AreEqual("", turn1.Text, "the withheld plain-text answer never reaches the client");

        // The render result is a descriptor the Ask page can deserialize, already verified server-side.
        var frc = turn1.Messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single(f => f.CallId == "call_r");
        Assert.IsInstanceOfType<string>(frc.Result, "wire contract: tool results arrive as JSON text");
        var descriptor = JsonSerializer.Deserialize<StarWarsData.Models.Queries.TextDescriptor>((string)frc.Result!, JsonSerializerOptions.Web)!;
        Assert.AreEqual("[Yoda](/knowledge-graph/nodes/100) was a Jedi Master, unlike Nobody.", descriptor.Sections.Single().Content);
        CollectionAssert.AreEqual(new int?[] { 100 }, descriptor.References!.Select(r => r.PageId).ToArray());
        Assert.AreEqual(AgentGuardrailOptions.RawPagesDisclaimer, descriptor.Disclaimer, "raw pages contributed → disclosure travels in the descriptor");

        // Second turn: the history the client re-posts (incl. the follow-up's call/result) is fully paired.
        history.AddRange(turn1.Messages);
        history.Add(new ChatMessage(ChatRole.User, "[CONTINUITY: Both] [PREFER: auto] thanks"));
        var turn2 = await CollectAsync(client, history, null, Ct);

        Assert.Contains("Turn two.", turn2.Text);
        var replayed = model.Calls[^1].SelectMany(m => m.Contents).ToList();
        var fcc = replayed.OfType<FunctionCallContent>().Select(f => f.CallId).ToHashSet();
        var frcIds = replayed.OfType<FunctionResultContent>().Select(f => f.CallId).ToHashSet();
        Assert.IsTrue(fcc.SetEquals(frcIds), $"unpaired tool calls in turn-2 history: FCC=[{string.Join(",", fcc)}] FRC=[{string.Join(",", frcIds)}]");
        Assert.Contains("call_r", fcc);
        Assert.IsFalse(model.Calls[^1].Any(m => m.Text.Contains("GUARDRAIL NOTE")), "corrective notes are never part of the conversation");
    }

    [TestMethod]
    public async Task Guardrail_RawPagesDisclaimer_IsAppendedToTheSameAssistantMessage()
    {
        var pages = AIFunctionFactory.Create((string name) => new[] { new { id = 5, name = "Dexter Jettster" } }, ToolNames.DataExplorer.SearchPages, "Raw pages.");
        var model = new ScriptedChatClient(
            (call, _, _) => call == 0 ? Call("call_p", ToolNames.DataExplorer.SearchPages, new Dictionary<string, object?> { ["name"] = "Dexter" }) : Text("Dexter Jettster ran a diner on Coruscant.")
        );
        await using var host = await AguiTestHost.StartAsync(model, serverTools: [pages]);

        var response = await CollectAsync(host.CreateAguiClient(), [new ChatMessage(ChatRole.User, "[CONTINUITY: Canon] Who is Dex?")], null, Ct);

        var answer = response.Messages.Single(m => m.Role == ChatRole.Assistant && m.Text.Length > 0);
        Assert.AreEqual($"Dexter Jettster ran a diner on Coruscant.\n\n*{AgentGuardrailOptions.RawPagesDisclaimer}*", answer.Text, "one assistant bubble: answer + disclosure");
    }

    [TestMethod]
    public async Task Guardrail_ShortCircuitResults_AreParseableJsonOnTheWire()
    {
        // Design-041: a tool result that is not valid JSON on the wire kills the whole turn in
        // AGUIChatClient. Every hook-produced result (repeat note, budget block) must parse.
        var invoked = 0;
        var serverTool = AIFunctionFactory.Create(
            (string query) =>
            {
                Interlocked.Increment(ref invoked);
                return "plain string result (not JSON)";
            },
            "keyword_search",
            "Search."
        );
        var model = new ScriptedChatClient(
            (call, _, _) => call < 12 ? Call($"call_{call}", "keyword_search", new Dictionary<string, object?> { ["query"] = call < 2 ? "same" : $"q{call}" }) : Text("done")
        );
        await using var host = await AguiTestHost.StartAsync(model, serverTools: [serverTool]);

        var response = await CollectAsync(host.CreateAguiClient(), [new ChatMessage(ChatRole.User, "go")], null, Ct);

        var results = response.Messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().ToDictionary(f => f.CallId, f => (string)f.Result!);
        using var repeat = JsonDocument.Parse(results["call_1"]);
        Assert.Contains("already made", repeat.RootElement.GetProperty("note").GetString()!);
        Assert.AreEqual("plain string result (not JSON)", repeat.RootElement.GetProperty("result").GetString());

        // Host budget is hardLimit 10: call #11 is refused by the budget and the model gets one
        // more iteration to answer; it asks for data again (#12), which ends the loop.
        using var blocked = JsonDocument.Parse(results["call_10"]);
        Assert.IsTrue(blocked.RootElement.GetProperty("blocked").GetBoolean());
        using var blockedAgain = JsonDocument.Parse(results["call_11"]);
        Assert.IsTrue(blockedAgain.RootElement.GetProperty("blocked").GetBoolean());
        Assert.AreEqual(9, invoked, "10 counted calls, one of them served from the repeat cache");
        Assert.AreEqual(12, model.Calls.Count, "the budget terminates the streaming tool loop once its refusal is ignored");
    }

    sealed class UserIdHandler(string userId) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.Headers.Add("X-User-Id", userId);
            return base.SendAsync(request, cancellationToken);
        }
    }

    // ---------------------------------------------------------------------
    // 8. Agent Skills (playbooks) over the wire — spec 046 FR-6
    // ---------------------------------------------------------------------

    /// <summary>
    /// <c>load_skill</c> is a server tool added by <c>AgentSkillsProvider</c>, not one of ours: it
    /// returns a plain (non-JSON) string and, by default, asks for approval. This is the full
    /// round trip the browser makes — load a playbook, call a data tool, answer — and then the
    /// second turn with that history re-posted, which is where a wire mismatch has bitten before
    /// (specs/041). The skills tools must cross as ordinary paired tool calls: no approval
    /// request, no unparseable result, nothing a page-control (client) tool could trip over.
    /// </summary>
    [TestMethod]
    [DataRow(AgentPlaybooks.Ask)]
    [DataRow(AgentPlaybooks.Copilot)]
    public async Task LoadSkill_RoundTrip_CrossesTheWire_AndTheHistoryReplaysOnTheNextTurn(string agentName)
    {
        var skillName = AgentPlaybooks.For(agentName)[0].Name;
        // The real search_entities result shape: one ranked group per name.
        var search = AIFunctionFactory.Create(
            (string query) =>
                new
                {
                    results = new[]
                    {
                        new
                        {
                            name = query,
                            matches = new[]
                            {
                                new
                                {
                                    pageId = 100,
                                    name = "Yoda",
                                    type = "Character",
                                    continuity = "Canon",
                                },
                            },
                        },
                    },
                },
            "search_entities",
            "Search."
        );
        var model = new ScriptedChatClient(
            (call, _, _) =>
                call switch
                {
                    0 => Call("call_skill", AgentSkillsProvider.LoadSkillToolName, new Dictionary<string, object?> { ["skillName"] = skillName }),
                    1 => Call("call_search", "search_entities", new Dictionary<string, object?> { ["query"] = "Yoda" }),
                    2 => Text("[Yoda](/graph-explorer/100) it is."),
                    _ => Text("Turn two."),
                }
        );
        await using var host = await AguiTestHost.StartAsync(model, serverTools: [search], contextProviders: [AgentPlaybooks.CreateSkillsProvider(agentName)!]);
        var client = host.CreateAguiClient();
        var history = new List<ChatMessage> { new(ChatRole.User, "[CONTINUITY: Both] who is Yoda?") };

        var turn1 = await CollectAsync(client, history, null, Ct);

        Assert.AreEqual(3, model.Calls.Count, "skill load, data call, answer — one request, no approval pause");
        Assert.AreEqual(1, host.RequestCount, "an approval request would have ended the response and needed a second POST the browser never sends");
        Assert.Contains("[Yoda](/graph-explorer/100) it is.", turn1.Text);

        // What the model was offered: load_skill only (no resource / script tools), with the playbook list in the instructions.
        var offered = model.Options[0]!.Tools!.Select(t => t.Name).ToList();
        CollectionAssert.Contains(offered, AgentSkillsProvider.LoadSkillToolName);
        CollectionAssert.DoesNotContain(offered, AgentSkillsProvider.ReadSkillResourceToolName);
        CollectionAssert.DoesNotContain(offered, AgentSkillsProvider.RunSkillScriptToolName);
        StringAssert.Contains(model.Options[0]!.Instructions, $"<name>{skillName}</name>");

        // On the wire: a paired call + result; the result is JSON text holding the playbook as a string.
        var contents = turn1.Messages.SelectMany(m => m.Contents).ToList();
        Assert.IsTrue(contents.OfType<FunctionCallContent>().Any(f => f.CallId == "call_skill" && f.Name == AgentSkillsProvider.LoadSkillToolName));
        var skillResult = contents.OfType<FunctionResultContent>().Single(f => f.CallId == "call_skill");
        Assert.IsInstanceOfType<string>(skillResult.Result, "wire contract: tool results arrive as JSON text");
        StringAssert.Contains(DecodeJsonText(skillResult.Result), AgentPlaybooks.For(agentName)[0].Instructions[..60]);

        // The model saw the playbook before its next step.
        var seenByModel = model.Calls[1].SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single(f => f.CallId == "call_skill");
        StringAssert.Contains(ResultAsString(seenByModel.Result), "<instructions>");

        // Second turn: the re-posted history (skill call + result included) is fully paired and accepted.
        history.AddRange(turn1.Messages);
        history.Add(new ChatMessage(ChatRole.User, "[CONTINUITY: Both] and where was he born?"));
        var turn2 = await CollectAsync(client, history, null, Ct);

        Assert.Contains("Turn two.", turn2.Text);
        var replayed = model.Calls[^1].SelectMany(m => m.Contents).ToList();
        var fcc = replayed.OfType<FunctionCallContent>().Select(f => f.CallId).ToHashSet();
        var frc = replayed.OfType<FunctionResultContent>().Select(f => f.CallId).ToHashSet();
        Assert.IsTrue(fcc.SetEquals(frc), $"unpaired tool calls in turn-2 history: FCC=[{string.Join(",", fcc)}] FRC=[{string.Join(",", frc)}]");
        Assert.Contains("call_skill", fcc);

        // …and the follow-up note tells the model the playbook and the entity are already there.
        var note = model.Calls[^1].Last(m => m.Role == ChatRole.System).Text;
        StringAssert.Contains(note, "Yoda = pageId 100");
        StringAssert.Contains(note, skillName);
    }

    /// <summary>
    /// A playbook load in the same model step as a page-control (client) tool call and a server
    /// data call: the mixed batch must stay paired (see scenario 3b), i.e. the skill tool behaves
    /// like any other server tool next to an approval-wrapped client tool.
    /// </summary>
    [TestMethod]
    public async Task LoadSkill_InTheSameStepAsAClientTool_AllCallsPaired()
    {
        var skillName = AgentPlaybooks.For(AgentPlaybooks.Copilot).Single(p => p.Name == "page-control").Name;
        var clientTool = AIFunctionFactory.Create((int pageId) => $"centred on {pageId}", "galaxy_map_navigate", "Navigate the map.");
        var model = new ScriptedChatClient(
            (call, _, _) =>
                call == 0
                    ?
                    [
                        new(ChatRole.Assistant, [new FunctionCallContent("call_skill", AgentSkillsProvider.LoadSkillToolName, new Dictionary<string, object?> { ["skillName"] = skillName })])
                        {
                            MessageId = "msg_mixed",
                        },
                        new(ChatRole.Assistant, [new FunctionCallContent("call_nav", "galaxy_map_navigate", new Dictionary<string, object?> { ["pageId"] = 4321 })])
                        {
                            MessageId = "msg_mixed",
                            FinishReason = ChatFinishReason.ToolCalls,
                        },
                    ]
                    : Text("Centred the map on Tatooine.")
        );
        await using var host = await AguiTestHost.StartAsync(model, contextProviders: [AgentPlaybooks.CreateSkillsProvider(AgentPlaybooks.Copilot)!]);
        var client = new ChatClientBuilder(host.CreateAguiClient()).UseFunctionInvocation().Build();

        var response = await CollectAsync(
            client,
            [new(ChatRole.User, "[CONTINUITY: Both][PAGE: galaxy-map][SUBJECT: Planet #4321 \"Tatooine\"] take me there")],
            new ChatOptions { Tools = [clientTool] },
            Ct
        );

        Assert.Contains("Centred the map on Tatooine.", response.Text);
        var last = model.Calls[^1].SelectMany(m => m.Contents).ToList();
        var fcc = last.OfType<FunctionCallContent>().Select(f => f.CallId).ToHashSet();
        var frc = last.OfType<FunctionResultContent>().Select(f => f.CallId).ToHashSet();
        Assert.IsTrue(fcc.SetEquals(frc), $"unpaired tool calls: FCC=[{string.Join(",", fcc)}] FRC=[{string.Join(",", frc)}]");
        CollectionAssert.AreEquivalent(new[] { "call_skill", "call_nav" }, fcc.ToList());
        StringAssert.Contains(ResultAsString(last.OfType<FunctionResultContent>().Single(f => f.CallId == "call_nav").Result), "centred on 4321", "the browser ran the page tool");
    }

    // ---------------------------------------------------------------------
    // 9. A page tool called with bad arguments — the turn must survive
    // ---------------------------------------------------------------------

    /// <summary>
    /// Seen in the browser (spec 046 Track D): the model called <c>timeline_select_event</c>
    /// without <c>pageId</c>, argument binding threw inside the client-side tool loop, and the
    /// whole Copilot turn ended in "Unexpected error". With the Frontend's <see cref="PageToolGuard"/>
    /// the failure is an ordinary tool result: it crosses the wire, the model corrects the call,
    /// and the page action runs once with the right argument.
    /// </summary>
    [TestMethod]
    [DataRow(true, DisplayName = "guarded (as CopilotSidebar wires it): the model corrects the call")]
    [DataRow(false, DisplayName = "unguarded: a bare 'function failed', repeated until the turn dies")]
    public async Task ClientTool_MissingRequiredArgument_IsCorrectable_WhenGuarded(bool guarded)
    {
        var selected = new ConcurrentBag<int>();
        var selectEvent = AIFunctionFactory.Create(
            (int pageId) =>
            {
                selected.Add(pageId);
                return $"Focused the event with pageId {pageId}.";
            },
            "timeline_select_event",
            "Focus an event."
        );
        var model = new ScriptedChatClient(
            (call, msgs, _) =>
                // A model that is told what is wrong fixes the call; one that only sees "function failed" repeats it.
                msgs.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Any(r => ResultAsString(r.Result).Contains("pageId (integer, required)"))
                    ? call == 1
                        ? Call("call_good", "timeline_select_event", new Dictionary<string, object?> { ["pageId"] = 452305 })
                        : Text("Focused the Battle of Yavin on the timeline.")
                    : Call($"call_bad{call}", "timeline_select_event") // no pageId
        );
        await using var host = await AguiTestHost.StartAsync(model);
        var client = new ChatClientBuilder(host.CreateAguiClient()).UseFunctionInvocation().Build();
        IList<AITool> tools = guarded ? PageToolGuard.Wrap([selectEvent]) : [selectEvent];
        var messages = new List<ChatMessage> { new(ChatRole.User, "[CONTINUITY: Canon][PAGE: timeline] open the Battle of Yavin") };

        if (!guarded)
        {
            // The client-side tool loop tolerates a few consecutive failures (each one a bare
            // "Error: Function failed." the model cannot act on), then lets the exception out:
            // CopilotSidebar shows "Unexpected error" and the turn is lost.
            await Assert.ThrowsAsync<ArgumentException>(() => CollectAsync(client, messages, new ChatOptions { Tools = tools }, Ct));
            Assert.IsEmpty(selected);
            return;
        }

        var response = await CollectAsync(client, messages, new ChatOptions { Tools = tools }, Ct);

        Assert.Contains("Focused the Battle of Yavin", response.Text);
        CollectionAssert.AreEqual(new[] { 452305 }, selected.ToArray(), "the page action ran once, with the corrected argument");

        // The guard must be invisible on the wire: the server is told about the tool, with its schema.
        var declared = model.Options[0]!.Tools!.Single(t => t.Name == "timeline_select_event");
        StringAssert.Contains(((AIFunctionDeclaration)declared).JsonSchema.GetRawText(), "pageId", "the wrapped tool's declaration reaches the model on the first request");
        var corrective = model.Calls[1].SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single(f => f.CallId == "call_bad0");
        StringAssert.Contains(ResultAsString(corrective.Result), "timeline_select_event did not run");
        StringAssert.Contains(ResultAsString(corrective.Result), "pageId (integer, required)");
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

    /// <summary>Stream <paramref name="text"/> in <paramref name="pieces"/> deltas of one message.</summary>
    static List<ChatResponseUpdate> TextDeltas(string text, int pieces)
    {
        var id = "msg_" + Guid.NewGuid().ToString("N")[..8];
        var size = Math.Max(1, (int)Math.Ceiling(text.Length / (double)pieces));
        var updates = new List<ChatResponseUpdate>();
        for (var i = 0; i < text.Length; i += size)
            updates.Add(new ChatResponseUpdate(ChatRole.Assistant, text.Substring(i, Math.Min(size, text.Length - i))) { MessageId = id });
        updates[^1].FinishReason = ChatFinishReason.Stop;
        return updates;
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
        public List<ChatOptions?> Options { get; } = [];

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
                Options.Add(options);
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

        public static async Task<AguiTestHost> StartAsync(
            IChatClient model,
            IList<AITool>? serverTools = null,
            bool rateLimit = false,
            AgentGuardrailOptions? guardrails = null,
            IEnumerable<AIContextProvider>? contextProviders = null
        )
        {
            // Production runs the hooks on both agents; default to the Copilot policy (streamed text).
            guardrails ??= AgentGuardrailOptions.Copilot;
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders();
            builder.Services.AddAGUIServer();
            builder.Services.AddScoped<CurrentRequestContext>();
            var httpContextAccessor = new HttpContextAccessor(); // AsyncLocal-backed: any instance sees the current request
            builder.Services.AddSingleton<IHttpContextAccessor>(httpContextAccessor);

            // Same shape as CopilotAgent/AskAIAgent: FIC (concurrent) → OutputGuardrailChatClient →
            // ReasoningEffortChatClient (production defaults: surface "none", ceiling "high") →
            // ChatClientAgent(as-is) → agent middleware (guardrail hooks, then tool-call budget).
            var defaults = new StarWarsData.Models.SettingsOptions();
            var chatClient = new ChatClientBuilder(model)
                .UseAgentPlaybookTools()
                .UseFunctionInvocation(configure: c => c.AllowConcurrentInvocation = true)
                .UseOutputGuardrails(guardrails, NullLogger.Instance)
                .Use(inner => new ReasoningEffortChatClient(inner, defaults.AskReasoningEffort, httpContextAccessor, defaults.MaxRequestReasoningEffort))
                .Build();
            AIAgent agent = chatClient.AsAIAgent(
                new ChatClientAgentOptions
                {
                    ChatOptions = new ChatOptions { Instructions = "test", Tools = serverTools ?? [] },
                    UseProvidedChatClientAsIs = true,
                    AIContextProviders = contextProviders,
                }
            );
            // Mirror CopilotAgent's function-level middleware (guardrail omitted: needs OpenAI).
            agent = agent.AsBuilder().UseAgentGuardrails(guardrails, NullLogger.Instance).UseToolCallBudget(softWarnAt: 6, hardLimit: 10, logger: NullLogger.Instance).Build();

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
                            ReasoningEffort = rc.ReasoningEffort,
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
