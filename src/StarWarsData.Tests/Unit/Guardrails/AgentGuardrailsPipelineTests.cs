using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using StarWarsData.Models.Queries;
using StarWarsData.Services;
using StarWarsData.Services.AI.Agents;
using StarWarsData.Services.AI.Guardrails;

namespace StarWarsData.Tests.Unit.Guardrails;

/// <summary>
/// The agent pre/post hooks and output guardrails (ADR-014) exercised through the same
/// pipeline shape production builds — <c>FunctionInvokingChatClient</c> (concurrent) →
/// <c>OutputGuardrailChatClient</c> → model, wrapped by <c>UseAgentGuardrails</c> +
/// <c>UseToolCallBudget</c> — with a scripted fake model. Runs are STREAMING unless a test
/// says otherwise, because that is the only mode production serves and the mode in which
/// the per-run state used to get lost.
/// </summary>
[TestClass]
[TestCategory(TestTiers.Unit)]
public class AgentGuardrailsPipelineTests
{
    public TestContext TestContext { get; set; } = null!;

    CancellationToken Ct => TestContext.CancellationToken;

    // ── f. Tool-call budget: survives streaming, thread-safe ────────────

    [TestMethod]
    [DataRow(true, DisplayName = "streaming")]
    [DataRow(false, DisplayName = "non-streaming")]
    public async Task Budget_HardLimit_IsEnforcedAcrossIterations(bool streaming)
    {
        var invoked = 0;
        var tool = AIFunctionFactory.Create(
            (int n) =>
            {
                Interlocked.Increment(ref invoked);
                return $"r{n}";
            },
            "lookup",
            "Lookup."
        );
        // One call per model iteration, forever — only the budget stops it.
        var model = new ScriptedModel((call, _, _) => Call($"c{call}", "lookup", new() { ["n"] = call }));
        var agent = BuildAgent(model, Options(), [tool], softWarnAt: 2, hardLimit: 3);

        var run = await RunAsync(agent, "go", streaming);

        Assert.AreEqual(3, invoked, "exactly hardLimit calls may execute");
        Assert.AreEqual(5, run.Results.Count, "the 4th call is refused and the model gets one more iteration; asking for data again (5th) ends the loop");
        Assert.Contains("budget exceeded", Raw(run.Results[3].Result));
        Assert.Contains("budget exceeded", Raw(run.Results[4].Result));
        Assert.AreEqual(5, model.Calls.Count, "no model call after the loop was terminated");
    }

    /// <summary>
    /// Found by the spec 046 golden set: once the hard limit really fired on streaming runs, a
    /// turn that hit it ended with tool results and NO answer (the loop was terminated before the
    /// model could reply). The model must get one iteration to answer from what it has.
    /// </summary>
    [TestMethod]
    [DataRow(true, DisplayName = "streaming")]
    [DataRow(false, DisplayName = "non-streaming")]
    public async Task Budget_HardLimit_StillLetsTheModelAnswer(bool streaming)
    {
        var invoked = 0;
        var tool = AIFunctionFactory.Create(
            (int n) =>
            {
                Interlocked.Increment(ref invoked);
                return $"r{n}";
            },
            "lookup",
            "Lookup."
        );
        // Four data calls (limit 3), then — told the budget is spent — a text answer.
        var model = new ScriptedModel((call, _, _) => call < 4 ? Call($"c{call}", "lookup", new() { ["n"] = call }) : Text("Here is what I found."));
        var agent = BuildAgent(model, Options(), [tool], softWarnAt: 2, hardLimit: 3);

        var run = await RunAsync(agent, "go", streaming);

        Assert.AreEqual(3, invoked);
        Assert.Contains("budget exceeded", Raw(run.Results[^1].Result));
        Assert.AreEqual("Here is what I found.", run.Text, "the answer reaches the user");
    }

    [TestMethod]
    public async Task Budget_HardLimit_DoesNotBlockTheAnswerRender()
    {
        var rendered = 0;
        var lookup = AIFunctionFactory.Create((int n) => $"r{n}", "lookup", "Lookup.");
        var render = AIFunctionFactory.Create(
            (string title) =>
            {
                Interlocked.Increment(ref rendered);
                return new { title };
            },
            "render_markdown",
            "Render."
        );
        // Ask-style turn: data calls past the limit, then the answer through a render tool.
        var model = new ScriptedModel(
            (call, _, _) =>
                call < 4 ? Call($"c{call}", "lookup", new() { ["n"] = call })
                : call == 4 ? Call("r", "render_markdown", new() { ["title"] = "Answer" })
                : Text("")
        );
        var agent = BuildAgent(model, Options(AssistantTextMode.Buffered, expectRender: true), [lookup, render], softWarnAt: 2, hardLimit: 3);

        var run = await RunAsync(agent, "go");

        Assert.AreEqual(1, rendered, "a render is the answer channel: it runs even though the data budget is spent");
        Assert.DoesNotContain("budget exceeded", Raw(run.Results[^1].Result));
    }

    [TestMethod]
    public async Task Budget_CountsConcurrentCallsExactly()
    {
        var invoked = 0;
        var tool = AIFunctionFactory.Create(
            async (int n) =>
            {
                Interlocked.Increment(ref invoked);
                await Task.Delay(5);
                return $"r{n}";
            },
            "lookup",
            "Lookup."
        );
        // 40 distinct calls in ONE iteration → invoked concurrently by FunctionInvokingChatClient.
        var model = new ScriptedModel((call, _, _) => call == 0 ? Calls(Enumerable.Range(0, 40).Select(i => ($"c{i}", "lookup", new Dictionary<string, object?> { ["n"] = i }))) : Text("done"));
        var agent = BuildAgent(model, Options(), [tool], softWarnAt: 10, hardLimit: 25);

        var run = await RunAsync(agent, "go");

        Assert.AreEqual(25, invoked, "a racy counter lets more (or fewer) than hardLimit through");
        Assert.AreEqual(15, run.Results.Count(r => Raw(r.Result).Contains("budget exceeded")));
    }

    [TestMethod]
    public async Task Budget_DuplicateRender_IsBlocked_OnStreamingRuns()
    {
        var rendered = 0;
        var render = AIFunctionFactory.Create(
            (string title) =>
            {
                Interlocked.Increment(ref rendered);
                return new { title };
            },
            "render_markdown",
            "Render."
        );
        var model = new ScriptedModel((call, _, _) => Call($"c{call}", "render_markdown", new() { ["title"] = $"t{call}" }));
        var agent = BuildAgent(model, Options(), [render]);

        var run = await RunAsync(agent, "go");

        Assert.AreEqual(1, rendered, "the second render_markdown must not execute");
        var blocked = JsonDocument.Parse(Raw(run.Results[^1].Result)).RootElement;
        Assert.IsTrue(blocked.GetProperty("blocked").GetBoolean(), "frontend relies on blocked=true to not draw an empty visualization");
        Assert.Contains("Duplicate render", blocked.GetProperty("message").GetString()!);
        Assert.AreEqual(2, model.Calls.Count, "the duplicate terminates the loop");
    }

    // ── e. Repeated identical call suppression ──────────────────────────

    [TestMethod]
    public async Task RepeatedIdenticalCall_ReturnsCachedResultWithNote_AndDoesNotReExecute()
    {
        var invoked = 0;
        var tool = AIFunctionFactory.Create(
            (string query, string? type) =>
            {
                Interlocked.Increment(ref invoked);
                return new[] { new { pageId = 7, name = "Yoda" } };
            },
            "search_entities",
            "Search."
        );
        var model = new ScriptedModel(
            (call, _, _) =>
                call switch
                {
                    0 => Call("c0", "search_entities", new() { ["query"] = "Yoda", ["type"] = "Character" }),
                    // same call again: different key order, different casing/whitespace, explicit null
                    1 => Call("c1", "search_entities", new() { ["type"] = "character", ["query"] = " yoda " }),
                    2 => Call("c2", "search_entities", new() { ["query"] = "Yoda", ["type"] = "Droid" }), // genuinely different
                    _ => Text("done"),
                }
        );
        var metrics = new GuardrailMetrics();
        var options = Options();
        var agent = BuildAgent(model, options, [tool]);

        var run = await RunAsync(agent, "who is yoda");

        Assert.AreEqual(2, invoked, "the identical second call must be served from the cache");
        var repeat = JsonDocument.Parse(Raw(run.Results.Single(r => r.CallId == "c1").Result)).RootElement;
        Assert.Contains("already made", repeat.GetProperty("note").GetString()!);
        Assert.AreEqual(7, repeat.GetProperty("result")[0].GetProperty("pageId").GetInt32(), "the cached result is included");
        Assert.IsFalse(Raw(run.Results.Single(r => r.CallId == "c2").Result).Contains("already made"));
        Assert.AreEqual(1, metrics.Count(options.AgentName, GuardrailTelemetry.Names.RepeatCall, "suppressed"));
    }

    [TestMethod]
    public async Task RepeatedIdenticalCall_InTheSameParallelBatch_ExecutesOnce()
    {
        var invoked = 0;
        var tool = AIFunctionFactory.Create(
            async (string query) =>
            {
                Interlocked.Increment(ref invoked);
                await Task.Delay(20);
                return "result for " + query;
            },
            "search_entities",
            "Search."
        );
        var model = new ScriptedModel(
            (call, _, _) => call == 0 ? Calls(Enumerable.Range(0, 5).Select(i => ($"c{i}", "search_entities", new Dictionary<string, object?> { ["query"] = "Leia" }))) : Text("done")
        );

        var run = await RunAsync(BuildAgent(model, Options(), [tool]), "leia");

        Assert.AreEqual(1, invoked);
        Assert.AreEqual(5, run.Results.Count, "every call still gets a result (OpenAI rejects unpaired calls)");
        Assert.AreEqual(4, run.Results.Count(r => Raw(r.Result).Contains("already made")));
    }

    [TestMethod]
    public async Task FailedCall_IsNotCached_SoARetryExecutes()
    {
        var invoked = 0;
        var tool = AIFunctionFactory.Create(
            (string query) =>
            {
                if (Interlocked.Increment(ref invoked) == 1)
                    throw new InvalidOperationException("transient");
                return "ok";
            },
            "search_entities",
            "Search."
        );
        var model = new ScriptedModel((call, _, _) => call < 2 ? Call($"c{call}", "search_entities", new() { ["query"] = "Leia" }) : Text("done"));

        var run = await RunAsync(BuildAgent(model, Options(), [tool]), "leia");

        Assert.AreEqual(2, invoked);
        Assert.Contains("ok", Raw(run.Results[^1].Result));
    }

    // ── a. Leaked protocol text ─────────────────────────────────────────

    const string Leak = """{"tool_uses":[{"recipient_name":"functions.search_entities","parameters":{"query":"Leia Organa"}}]}""";

    [TestMethod]
    [DataRow(AssistantTextMode.Streamed, DisplayName = "streamed text (Copilot)")]
    [DataRow(AssistantTextMode.Buffered, DisplayName = "buffered text (Ask)")]
    public async Task ProtocolLeak_IsNeverShown_AndOneCorrectiveRetryRecovers(AssistantTextMode mode)
    {
        var tool = AIFunctionFactory.Create((string query) => new[] { new { pageId = 99, name = "Leia Organa" } }, "search_entities", "Search.");
        var model = new ScriptedModel(
            (call, msgs, _) =>
                call switch
                {
                    0 => Text(Leak, pieces: 9),
                    1 => Call("c1", "search_entities", new() { ["query"] = "Leia Organa" }),
                    _ => Text("Leia Organa was a princess of Alderaan."),
                }
        );
        var metrics = new GuardrailMetrics();
        var options = Options(mode);

        var run = await RunAsync(BuildAgent(model, options, [tool]), "who is leia");

        Assert.DoesNotContain("tool_uses", run.Text);
        Assert.DoesNotContain("recipient_name", run.Text);
        Assert.AreEqual("Leia Organa was a princess of Alderaan.", run.Text);
        Assert.AreEqual(3, model.Calls.Count, "leak → retry → answer after the tool");

        // The retry carried the corrective note; later iterations do not (it is not part of the history).
        Assert.IsTrue(model.Calls[1].Any(m => m.Role == ChatRole.System && m.Text.Contains("GUARDRAIL NOTE")), "retry must carry the corrective note");
        Assert.IsFalse(model.Calls[1].Any(m => m.Text.Contains("tool_uses")), "the leaked text must not be fed back");
        Assert.IsFalse(model.Calls[2].Any(m => m.Text.Contains("GUARDRAIL NOTE")), "the note is ephemeral");
        Assert.AreEqual(1, metrics.Count(options.AgentName, GuardrailTelemetry.Names.ProtocolLeak, "retried"));
    }

    [TestMethod]
    public async Task ProtocolLeak_RetryIsBoundedToOnePerTurn_ThenScrubbedWithAnHonestFallback()
    {
        var model = new ScriptedModel((_, _, _) => Text(Leak)); // leaks every time
        var metrics = new GuardrailMetrics();
        var options = Options();

        var run = await RunAsync(BuildAgent(model, options, []), "who is leia");

        Assert.AreEqual(2, model.Calls.Count, "exactly one retry — never a loop");
        Assert.AreEqual(OutputGuardrailChatClient.LeakFallbackMessage, run.Text);
        Assert.AreEqual(1, metrics.Count(options.AgentName, GuardrailTelemetry.Names.ProtocolLeak, "retried"));
        Assert.AreEqual(1, metrics.Count(options.AgentName, GuardrailTelemetry.Names.ProtocolLeak, "scrubbed"));
    }

    [TestMethod]
    public async Task ProtocolLeak_AfterVisibleProse_KeepsTheProse_AndTellsTheModelWhatTheUserSaw()
    {
        var model = new ScriptedModel((call, _, _) => call == 0 ? Text("Certainly, sir.\n" + Leak, pieces: 6) : Text("Leia was a senator."));

        var run = await RunAsync(BuildAgent(model, Options(AssistantTextMode.Streamed), []), "who is leia");

        Assert.Contains("Certainly, sir.", run.Text);
        Assert.Contains("Leia was a senator.", run.Text);
        Assert.DoesNotContain("tool_uses", run.Text);
        Assert.IsTrue(model.Calls[1].Any(m => m.Role == ChatRole.Assistant && m.Text.Contains("Certainly, sir.")), "the already-shown prefix is replayed so the model continues");
    }

    // ── b. Link + reference verification ────────────────────────────────

    [TestMethod]
    public async Task StreamedAnswer_UnverifiedLinksAreStripped_VerifiedLinksSurvive()
    {
        var tool = AIFunctionFactory.Create(
            (string query) => new[] { new { pageId = 452390, name = "Anakin Skywalker" }, new { pageId = 452164, name = "Obi-Wan Kenobi" } },
            "search_entities",
            "Search."
        );
        var model = new ScriptedModel(
            (call, _, _) =>
                call == 0
                    ? Call("c0", "search_entities", new() { ["query"] = "Anakin" })
                    : Text("[Anakin Skywalker](/graph-explorer/452390) was trained by [Obi-Wan Kenobi](/graph-explorer/452390) and knew [Padmé](/graph-explorer/31337).", pieces: 11)
        );
        var metrics = new GuardrailMetrics();
        var options = Options();

        var run = await RunAsync(BuildAgent(model, options, [tool]), "anakin?");

        Assert.AreEqual("[Anakin Skywalker](/graph-explorer/452390) was trained by [Obi-Wan Kenobi](/graph-explorer/452164) and knew Padmé.", run.Text);
        Assert.AreEqual(1, metrics.Count(options.AgentName, GuardrailTelemetry.Names.Link, LinkVerifier.Reasons.UnverifiedPageId));
        Assert.AreEqual(1, metrics.Count(options.AgentName, GuardrailTelemetry.Names.Link, LinkVerifier.Reasons.MismatchedPageId));
    }

    [TestMethod]
    public async Task HistoryToolResults_AndSubjectEnvelope_CountAsEvidence()
    {
        var model = new ScriptedModel((_, _, _) => Text("See [Tatooine](/graph-explorer/4321) and [Shmi](/graph-explorer/55), not [Mace](/graph-explorer/777)."));
        var history = new List<ChatMessage>
        {
            new(ChatRole.User, "[CONTINUITY: Canon] who lived there?"),
            new(ChatRole.Assistant, [new FunctionCallContent("old", "search_entities", new Dictionary<string, object?> { ["query"] = "Shmi" })]),
            // AG-UI replays a prior tool result as a string holding JSON text.
            new(ChatRole.Tool, [new FunctionResultContent("old", """[{"pageId":55,"name":"Shmi Skywalker"}]""")]),
            new(ChatRole.User, "[CONTINUITY: Canon][PAGE: galaxy-map][SUBJECT: Planet #4321 \"Tatooine\"] and this one?"),
        };

        var run = await RunAsync(BuildAgent(model, Options(), []), history);

        Assert.AreEqual("See [Tatooine](/graph-explorer/4321) and [Shmi](/graph-explorer/55), not Mace.", run.Text);
    }

    [TestMethod]
    public async Task RenderResult_UnverifiedReferencesAndLinksAreStripped()
    {
        var search = AIFunctionFactory.Create(
            (string query) =>
                new[]
                {
                    new
                    {
                        pageId = 100,
                        name = "Yoda",
                        wikiUrl = "https://starwars.fandom.com/wiki/Yoda",
                    },
                },
            "search_entities",
            "Search."
        );
        var render = new ComponentToolkit().AsAIFunctions(JsonSerializerOptions.Web).Single(t => t.Name == ToolNames.Component.RenderMarkdown);
        var model = new ScriptedModel(
            (call, _, _) =>
                call switch
                {
                    0 => Call("c0", "search_entities", new() { ["query"] = "Yoda" }),
                    1 => Call(
                        "c1",
                        ToolNames.Component.RenderMarkdown,
                        new()
                        {
                            ["title"] = "Yoda",
                            ["sections"] = JsonSerializer.SerializeToElement(
                                new[]
                                {
                                    new
                                    {
                                        heading = "Overview",
                                        content = "[Yoda](https://starwars.fandom.com/wiki/Yoda) trained [Dooku](https://starwars.fandom.com/wiki/Dooku) — see [node](/knowledge-graph/nodes/100) and [bogus](/knowledge-graph/nodes/424242).",
                                    },
                                }
                            ),
                            ["references"] = JsonSerializer.SerializeToElement(
                                new object[] { 100, 424242, new { title = "Made up", url = "https://starwars.fandom.com/wiki/Made_Up" }, new { pageId = 100 } }
                            ),
                        }
                    ),
                    _ => Text(""),
                }
        );
        var metrics = new GuardrailMetrics();
        var options = Options(AssistantTextMode.Buffered);

        var run = await RunAsync(BuildAgent(model, options, [search, render]), "yoda");

        var descriptor = JsonDocument.Parse(Raw(run.Results.Single(r => r.CallId == "c1").Result)).RootElement;
        var content = descriptor.GetProperty("sections")[0].GetProperty("content").GetString();
        Assert.AreEqual("[Yoda](https://starwars.fandom.com/wiki/Yoda) trained Dooku — see [node](/knowledge-graph/nodes/100) and bogus.", content);
        var refs = descriptor.GetProperty("references").EnumerateArray().ToList();
        Assert.HasCount(2, refs, "only the two references to the pageId a tool returned survive");
        Assert.IsTrue(refs.All(r => r.GetProperty("pageId").GetInt32() == 100));
        Assert.AreEqual(2, metrics.Count(options.AgentName, GuardrailTelemetry.Names.Reference));
        Assert.AreEqual(2, metrics.Count(options.AgentName, GuardrailTelemetry.Names.Link));
        Assert.IsFalse(descriptor.TryGetProperty("disclaimer", out _), "no raw-pages tool ran");
    }

    [TestMethod]
    public async Task RenderGraph_RootEntityIdNotFromAnyTool_IsRejected_ThenACorrectedCallRenders()
    {
        var search = AIFunctionFactory.Create((string query) => new[] { new { pageId = 452390, name = "Anakin Skywalker" } }, "search_entities", "Search.");
        var render = new ComponentToolkit().AsAIFunctions(JsonSerializerOptions.Web).Single(t => t.Name == ToolNames.Component.RenderGraph);
        Dictionary<string, object?> GraphArgs(int root) =>
            new()
            {
                ["rootEntityId"] = root,
                ["rootEntityName"] = "Anakin Skywalker",
                ["title"] = "Anakin",
                ["labels"] = JsonSerializer.SerializeToElement(new[] { "child_of" }),
            };
        var model = new ScriptedModel(
            (call, _, _) =>
                call switch
                {
                    0 => Call("c0", ToolNames.Component.RenderGraph, GraphArgs(123456)), // invented id, no lookup first
                    1 => Call("c1", "search_entities", new() { ["query"] = "Anakin" }),
                    2 => Call("c2", ToolNames.Component.RenderGraph, GraphArgs(452390)),
                    _ => Text(""),
                }
        );

        var run = await RunAsync(BuildAgent(model, Options(AssistantTextMode.Buffered), [search, render]), "[CONTINUITY: Both] [PREFER: graph] anakin's graph");

        var rejected = JsonDocument.Parse(Raw(run.Results.Single(r => r.CallId == "c0").Result)).RootElement;
        Assert.IsTrue(rejected.GetProperty("blocked").GetBoolean());
        Assert.Contains("rootEntityId=123456", rejected.GetProperty("message").GetString()!);
        var rendered = JsonDocument.Parse(Raw(run.Results.Single(r => r.CallId == "c2").Result)).RootElement;
        Assert.AreEqual(452390, rendered.GetProperty("rootEntityId").GetInt32(), "the corrected call is NOT treated as a duplicate render");
    }

    // ── c. Raw-pages disclaimer ─────────────────────────────────────────

    [TestMethod]
    public async Task RawPagesTool_Contributing_AttachesDisclaimerToTheRenderDescriptor()
    {
        var pages = AIFunctionFactory.Create((string name) => new[] { new { id = 5, name = "Dexter Jettster" } }, ToolNames.DataExplorer.SearchPages, "Raw pages.");
        var render = new ComponentToolkit().AsAIFunctions(JsonSerializerOptions.Web).Single(t => t.Name == ToolNames.Component.RenderMarkdown);
        var model = new ScriptedModel(
            (call, _, _) =>
                call switch
                {
                    0 => Call("c0", ToolNames.DataExplorer.SearchPages, new() { ["name"] = "Dexter" }),
                    1 => Call(
                        "c1",
                        ToolNames.Component.RenderMarkdown,
                        new() { ["title"] = "Dex", ["sections"] = JsonSerializer.SerializeToElement(new[] { new { heading = "Who", content = "A Besalisk cook." } }) }
                    ),
                    _ => Text(""),
                }
        );

        var run = await RunAsync(BuildAgent(model, Options(AssistantTextMode.Buffered), [pages, render]), "dex?");

        var descriptor = JsonDocument.Parse(Raw(run.Results.Single(r => r.CallId == "c1").Result)).RootElement;
        Assert.AreEqual(AgentGuardrailOptions.RawPagesDisclaimer, descriptor.GetProperty("disclaimer").GetString());
        Assert.AreEqual(
            AgentGuardrailOptions.RawPagesDisclaimer,
            JsonSerializer.Deserialize<StarWarsData.Models.Queries.TextDescriptor>(descriptor.GetRawText())!.Disclaimer,
            "the frontend model reads it"
        );
        Assert.DoesNotContain("less canonical", run.Text, "it is not repeated as trailing text once a descriptor carries it");
    }

    [TestMethod]
    [DataRow(true, false, true, DisplayName = "raw pages contributed → appended")]
    [DataRow(false, false, false, DisplayName = "raw pages returned nothing → not appended")]
    [DataRow(true, true, false, DisplayName = "model already disclosed (legacy wording) → not duplicated")]
    public async Task RawPagesTool_TextAnswer_GetsTheDisclaimerExactlyOnce(bool hasData, bool modelDiscloses, bool expectAppended)
    {
        var pages = AIFunctionFactory.Create((string name) => hasData ? [new { id = 5, name = "Dexter Jettster" }] : Array.Empty<object>(), ToolNames.DataExplorer.SearchPages, "Raw pages.");
        const string legacy = "\n\n*Note: this is from raw article text and may be less canonical.*";
        var model = new ScriptedModel(
            (call, _, _) => call == 0 ? Call("c0", ToolNames.DataExplorer.SearchPages, new() { ["name"] = "Dexter" }) : Text("Dexter Jettster ran a diner." + (modelDiscloses ? legacy : ""))
        );

        var run = await RunAsync(BuildAgent(model, Options(), [pages]), "dex?");

        var occurrences = run.Text.Split("less canonical").Length - 1;
        Assert.AreEqual(hasData ? 1 : 0, occurrences);
        Assert.AreEqual(expectAppended, run.Text.EndsWith($"*{AgentGuardrailOptions.RawPagesDisclaimer}*", StringComparison.Ordinal));
        if (expectAppended)
        {
            var answerMessageId = run.Updates.First(u => u.Contents.OfType<TextContent>().Any(t => t.Text.Contains("Dexter"))).MessageId;
            Assert.IsNotNull(answerMessageId);
            Assert.AreEqual(answerMessageId, run.Updates[^1].MessageId, "the disclaimer continues the answer's message, so clients append it to the same bubble");
        }
    }

    /// <summary>
    /// The consolidated <c>search_pages</c> (ADR-013) returns one object: the rows in <c>pages</c>
    /// plus a source line and, on a miss, discovery lists. Only rows mean raw text contributed.
    /// </summary>
    [TestMethod]
    [DataRow(true, DisplayName = "search_pages returned pages → disclaimer")]
    [DataRow(false, DisplayName = "search_pages miss with discovery lists → no disclaimer")]
    public async Task RawPagesTool_ConsolidatedResultShape_IsJudgedByItsPagesList(bool hasData)
    {
        var pages = AIFunctionFactory.Create(
            (string name) =>
                hasData
                    ? (object)new { pages = new[] { new { id = 5, name = "Dexter Jettster" } }, source = "raw wiki infobox text" }
                    : new
                    {
                        pages = Array.Empty<object>(),
                        source = "raw wiki infobox text",
                        availableLabels = new[] { new { label = "Born", pageCount = 9 } },
                        note = "No page has that value.",
                    },
            ToolNames.DataExplorer.SearchPages,
            "Raw pages."
        );
        var model = new ScriptedModel((call, _, _) => call == 0 ? Call("c0", ToolNames.DataExplorer.SearchPages, new() { ["name"] = "Dexter" }) : Text("Dexter Jettster ran a diner."));

        var run = await RunAsync(BuildAgent(model, Options(), [pages]), "dex?");

        Assert.AreEqual(hasData, run.Text.Contains(AgentGuardrailOptions.RawPagesDisclaimer, StringComparison.Ordinal));
    }

    // ── d. Render expected (Ask) ────────────────────────────────────────

    [TestMethod]
    public async Task RenderExpected_PlainTextAnswer_TriggersOneFollowUp_ThatRendersAndEndsTheTurn()
    {
        var search = AIFunctionFactory.Create((string query) => new[] { new { pageId = 100, name = "Yoda" } }, "search_entities", "Search.");
        var renderTools = new ComponentToolkit().AsAIFunctions(JsonSerializerOptions.Web);
        var model = new ScriptedModel(
            (call, msgs, opts) =>
                call switch
                {
                    0 => Call("c0", "search_entities", new() { ["query"] = "Yoda" }),
                    1 => Text("Yoda was a Jedi Master."), // plain text although the user picked Markdown mode
                    _ => Call(
                        "c2",
                        ToolNames.Component.RenderMarkdown,
                        new() { ["title"] = "Yoda", ["sections"] = JsonSerializer.SerializeToElement(new[] { new { heading = "Yoda", content = "Yoda was a Jedi Master." } }) }
                    ),
                }
        );
        var metrics = new GuardrailMetrics();
        var options = Options(AssistantTextMode.Buffered, expectRender: true);

        var run = await RunAsync(BuildAgent(model, options, [search, .. renderTools]), "[CONTINUITY: Both] [PREFER: markdown] who is yoda");

        Assert.AreEqual(3, model.Calls.Count, "search, plain answer, ONE follow-up; the render ends the turn (no 4th model call)");
        Assert.AreEqual("", run.Text, "the plain-text answer is withheld — the render replaces it");
        Assert.IsTrue(run.Results.Any(r => r.CallId == "c2" && Raw(r.Result).Contains("Jedi Master")), "the follow-up rendered");

        // The follow-up offered ONLY render tools, required one, and carried the note + the withheld answer.
        var followUp = model.Options[2]!;
        Assert.IsTrue(followUp.Tools!.All(t => t.Name.StartsWith("render_")), "follow-up must not be able to call data tools");
        Assert.AreEqual(ChatToolMode.RequireAny, followUp.ToolMode);
        Assert.IsTrue(model.Calls[2].Any(m => m.Role == ChatRole.System && m.Text.Contains(ToolNames.Component.RenderMarkdown)));
        Assert.IsTrue(model.Calls[2].Any(m => m.Role == ChatRole.Assistant && m.Text.Contains("Yoda was a Jedi Master.")));
        Assert.IsTrue(model.Options[1]!.Tools!.Any(t => t.Name == "search_entities"), "ordinary iterations keep the full tool list");
        Assert.AreEqual(1, metrics.Count(options.AgentName, GuardrailTelemetry.Names.RenderExpected, "follow_up"));
    }

    [TestMethod]
    [DataRow("[CONTINUITY: Both] [PREFER: auto] hello there", false, DisplayName = "conversational turn, no tools → plain text is fine")]
    [DataRow("[CONTINUITY: Both] [PREFER: auto] show a chart of battles per era", true, DisplayName = "visual intent in the wording → follow-up")]
    [DataRow("[CONTINUITY: Both] [PREFER: chart] battles per era", true, DisplayName = "explicit mode → follow-up")]
    public async Task RenderExpected_OnlyWhenTheTurnCallsForARender(string prompt, bool expectFollowUp)
    {
        var renderTools = new ComponentToolkit().AsAIFunctions(JsonSerializerOptions.Web);
        var model = new ScriptedModel((call, _, _) => Text(call == 0 ? "General Kenobi!" : "")); // a follow-up that yields nothing

        var run = await RunAsync(BuildAgent(model, Options(AssistantTextMode.Buffered, expectRender: true), [.. renderTools]), prompt);

        Assert.AreEqual(expectFollowUp ? 2 : 1, model.Calls.Count);
        Assert.AreEqual("General Kenobi!", run.Text, "when the follow-up produces nothing, the withheld answer is shown after all");
    }

    [TestMethod]
    public async Task RenderExpected_RespectsTheToolCallBudget()
    {
        var search = AIFunctionFactory.Create((int n) => $"r{n}", "lookup", "Lookup.");
        var renderTools = new ComponentToolkit().AsAIFunctions(JsonSerializerOptions.Web);
        // Two lookups exhaust a budget of 2, then a plain-text answer.
        var model = new ScriptedModel((call, _, _) => call < 2 ? Call($"c{call}", "lookup", new() { ["n"] = call }) : Text("Here is what I found."));

        var run = await RunAsync(BuildAgent(model, Options(AssistantTextMode.Buffered, expectRender: true), [search, .. renderTools], softWarnAt: 1, hardLimit: 2), "[PREFER: chart] x");

        Assert.AreEqual(3, model.Calls.Count, "no follow-up when the budget has no room for the render call");
        Assert.AreEqual("Here is what I found.", run.Text);
    }

    // ── g. Input pre-hooks ──────────────────────────────────────────────

    [TestMethod]
    public async Task Input_IsSanitised_AndCapped_BeforeTheModelSeesIt()
    {
        var model = new ScriptedModel((_, _, _) => Text("ok"));
        var options = Options() with { MaxUserMessageChars = 60 };
        var prompt = "[CONTINUITY: Canon] Who​ is ‮Yoda?" + new string('x', 200);

        await RunAsync(
            BuildAgent(model, options, []),
            [new ChatMessage(ChatRole.User, "earlier\u0007 question"), new ChatMessage(ChatRole.Assistant, "earlier answer"), new ChatMessage(ChatRole.User, prompt)]
        );

        var seen = model.Calls.Single().Where(m => m.Role == ChatRole.User).Select(m => m.Text).ToList();
        Assert.AreEqual("earlier question", seen[0], "history is cleaned too (the client replays it raw)");
        Assert.AreEqual(60, seen[1].Length);
        Assert.StartsWith("[CONTINUITY: Canon] Who is Yoda?", seen[1]);
    }

    [TestMethod]
    public void PrepareTurn_ReadsPreferModeAndVisualIntent()
    {
        var middleware = new AgentGuardrailsMiddleware(Options(), NullLogger.Instance);

        var explicitMode = new AgentTurnState();
        middleware.PrepareTurn(explicitMode, [new ChatMessage(ChatRole.User, "[CONTINUITY: Canon] [PREFER: family_tree] Skywalkers")]);
        Assert.AreEqual("family_tree", explicitMode.PreferMode);
        Assert.AreEqual(ToolNames.Component.RenderFamilyTree, AgentGuardrailOptions.RenderToolForMode(explicitMode.PreferMode));

        var auto = new AgentTurnState();
        middleware.PrepareTurn(auto, [new ChatMessage(ChatRole.User, "[CONTINUITY: Canon] [PREFER: auto] [PAGE: timeline] who trained Dooku?")]);
        Assert.IsNull(auto.PreferMode);
        Assert.IsFalse(auto.VisualIntent, "envelope tags (PAGE: timeline) are not the user's wording");

        var visual = new AgentTurnState();
        middleware.PrepareTurn(visual, [new ChatMessage(ChatRole.User, "[PREFER: auto] Show me a bar chart of Sith by era")]);
        Assert.IsTrue(visual.VisualIntent);
    }

    // ── h. Topic guardrail: fail-open is deliberate and visible ─────────

    [TestMethod]
    [DataRow("throw", "error_fail_open")]
    [DataRow("garbage", "unparseable_fail_open")]
    [DataRow("empty", "unparseable_fail_open")]
    [DataRow("on-topic", "allowed")]
    [DataRow("off-topic", "blocked")]
    public async Task TopicGuardrail_Outcome_IsRecorded_AndClassifierFailuresFailOpen(string classifierBehaviour, string expectedOutcome)
    {
        var classifier = new ScriptedModel(
            (_, _, _) =>
                classifierBehaviour switch
                {
                    "throw" => throw new HttpRequestException("classifier down"),
                    "garbage" => Text("not json at all"),
                    "empty" => Text(""),
                    "on-topic" => Text("""{"is_star_wars_related":true,"reason":"lore"}"""),
                    _ => Text("""{"is_star_wars_related":false,"reason":"recipe"}"""),
                }
        );
        var metrics = new GuardrailMetrics();
        var guardrail = new StarWarsTopicGuardrail(classifier, aiStatus: null, logger: NullLogger.Instance);
        var turn = new AgentTurnState { AgentName = "topic-" + Guid.NewGuid().ToString("N") };

        // Run the classifier inside a pinned turn, the way the agent pipeline does.
        var offTopic = false;
        await foreach (var verdict in AgentTurnState.PinAsync(turn, Classify(), Ct))
            offTopic = verdict;

        Assert.AreEqual(expectedOutcome == "blocked", offTopic, "only a successful 'not Star Wars' verdict blocks");
        Assert.AreEqual(1, metrics.Count(turn.AgentName, GuardrailTelemetry.Names.Topic, expectedOutcome));

        async IAsyncEnumerable<bool> Classify()
        {
            yield return await guardrail.IsOffTopicAsync([new ChatMessage(ChatRole.User, "[CONTINUITY: Canon] how do I bake bread?")], Ct);
        }
    }

    // ── Turn state plumbing ─────────────────────────────────────────────

    [TestMethod]
    public async Task TurnState_StaysAmbient_AcrossStreamingYields()
    {
        var turn = new AgentTurnState();
        var seen = new List<AgentTurnState?>();

        async IAsyncEnumerable<int> Inner()
        {
            for (var i = 0; i < 3; i++)
            {
                seen.Add(AgentTurnState.Current);
                await Task.Yield();
                yield return i;
            }
        }

        await foreach (var _ in AgentTurnState.PinAsync(turn, Inner(), Ct))
        {
            Assert.IsNull(AgentTurnState.Current, "the pin must not leak into the consumer's context");
            await Task.Delay(1, Ct);
        }

        Assert.HasCount(3, seen);
        Assert.IsTrue(seen.All(s => ReferenceEquals(s, turn)), "every pull of the inner stream must see the turn");
    }

    // ── h2. Per-tool call limit ─────────────────────────────────────────

    [TestMethod]
    public async Task PerTurnCallLimit_ThirdSemanticSearch_IsNotRun_AndTheModelIsToldToAnswer()
    {
        var executed = 0;
        var semantic = AIFunctionFactory.Create(
            (string query) =>
            {
                Interlocked.Increment(ref executed);
                return new
                {
                    results = new[]
                    {
                        new
                        {
                            pageId = 7,
                            title = "Order 66",
                            text = query,
                        },
                    },
                };
            },
            ToolNames.GraphRAG.SemanticSearch,
            "Passages."
        );
        var other = AIFunctionFactory.Create((int n) => $"r{n}", "lookup", "Lookup.");
        // Five reworded queries (so the repeat cache does not apply), one per step, then a lookup.
        var model = new ScriptedModel(
            (call, _, _) =>
                call < 5 ? Call($"s{call}", ToolNames.GraphRAG.SemanticSearch, new() { ["query"] = $"why did the Jedi miss Palpatine, attempt {call}" })
                : call == 5 ? Call("l", "lookup", new() { ["n"] = 1 })
                : Text("answer")
        );
        var metrics = new GuardrailMetrics();
        var options = Options();

        var run = await RunAsync(BuildAgent(model, options, [semantic, other]), "why did the Jedi miss Palpatine?");

        Assert.AreEqual(2, executed, "the default limit for semantic_search is 2 per turn");
        var refused = run.Results.Where(r => r.CallId.StartsWith('s')).Skip(2).Select(r => JsonDocument.Parse(Raw(r.Result)).RootElement).ToList();
        Assert.AreEqual(3, refused.Count);
        Assert.IsTrue(refused.All(r => r.GetProperty("blocked").GetBoolean()));
        StringAssert.Contains(refused[0].GetProperty("message").GetString(), "Answer from the results you already have");
        Assert.AreEqual("r1", Raw(run.Results.Single(r => r.CallId == "l").Result).Trim('"'), "other tools are unaffected");
        Assert.AreEqual(3, metrics.Count(options.AgentName, GuardrailTelemetry.Names.ToolBudget, "per_tool_limit"));
        Assert.AreEqual("answer", run.Text);
    }

    // ── h3. Step cap and empty-result streak: the turn must still answer ─

    /// <summary>
    /// Found by the golden set (track D): a model that makes ONE call per step reached the tool
    /// loop's step cap (12) before the call budget (15); the loop stopped and the page showed
    /// nothing. With the cap known to the budget, data calls are refused one step early and the
    /// last step is the answer.
    /// </summary>
    [TestMethod]
    [DataRow(false, DisplayName = "cap unknown to the budget: tool results, no answer (the bug)")]
    [DataRow(true, DisplayName = "cap honoured: refused one step early, the last step answers")]
    public async Task StepCap_OneCallPerStep_StillEndsWithAnAnswer(bool honourIterationLimit)
    {
        var executed = 0;
        var lookup = AIFunctionFactory.Create(
            (int n) =>
            {
                Interlocked.Increment(ref executed);
                return new { rows = new[] { new { label = "x", count = n + 1 } } };
            },
            "lookup",
            "Lookup."
        );
        var render = AIFunctionFactory.Create((string title) => new { title }, "render_markdown", "Render.");
        // Keeps fetching, one call per step, until a result tells it the turn is out of steps.
        var model = new ScriptedModel(
            (call, msgs, _) =>
                msgs.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Any(r => Raw(r.Result).Contains("out of steps"))
                    ? Call("r", "render_markdown", new() { ["title"] = "Answer" })
                    : Call($"c{call}", "lookup", new() { ["n"] = call })
        );
        var metrics = new GuardrailMetrics();
        var options = Options(AssistantTextMode.Buffered, expectRender: true, endTurnAfterRender: true);

        var run = await RunAsync(BuildAgent(model, options, [lookup, render], softWarnAt: 20, hardLimit: 30, honourIterationLimit: honourIterationLimit), "go");

        var rendered = run.Results.Any(r => r.CallId == "r" && Raw(r.Result).Contains("Answer"));
        if (!honourIterationLimit)
        {
            Assert.IsFalse(rendered, "without the fix the loop runs out of steps mid-research");
            Assert.AreEqual(12, executed);
            return;
        }

        Assert.IsTrue(rendered, "the answer render ran in the last step");
        Assert.AreEqual(10, executed, "steps 1–10 fetch, step 11 is refused, step 12 answers");
        Assert.AreEqual(1, metrics.Count(options.AgentName, GuardrailTelemetry.Names.ToolBudget, "iteration_limit"));
    }

    [TestMethod]
    public async Task EmptyResultStreak_FourthGuessIsRefused_OtherToolsAndNonEmptyResultsAreNot()
    {
        var counted = 0;
        // count_entities-shaped: empty unless grouped by "species".
        var count = AIFunctionFactory.Create(
            (string groupBy) =>
            {
                Interlocked.Increment(ref counted);
                return groupBy == "species"
                    ? (object)new { rows = new[] { new { label = "Human", count = 12 } }, total = 12 }
                    : new
                    {
                        rows = Array.Empty<object>(),
                        total = 0,
                        note = "No Character has that property.",
                        suggestions = new[] { "relationships: species (10518)" },
                    };
            },
            ToolNames.KGAnalytics.CountEntities,
            "Count."
        );
        var lookup = AIFunctionFactory.Create((int n) => $"r{n}", "lookup", "Lookup.");
        string[] guesses = ["race", "kind", "people", "ethnicity", "species"];
        var model = new ScriptedModel(
            (call, _, _) =>
                call < 5 ? Call($"c{call}", ToolNames.KGAnalytics.CountEntities, new() { ["groupBy"] = guesses[call] })
                : call == 5 ? Call("l", "lookup", new() { ["n"] = 1 })
                : Text("answer")
        );
        var metrics = new GuardrailMetrics();
        var options = Options();

        var run = await RunAsync(BuildAgent(model, options, [count, lookup]), "species of the Jedi");

        Assert.AreEqual(3, counted, "three empty results, then the tool is closed for the turn — even for the guess that would have worked");
        var refused = JsonDocument.Parse(Raw(run.Results.Single(r => r.CallId == "c3").Result)).RootElement;
        Assert.IsTrue(refused.GetProperty("blocked").GetBoolean());
        StringAssert.Contains(refused.GetProperty("message").GetString(), "returned nothing 3 times");
        StringAssert.Contains(Raw(run.Results.Single(r => r.CallId == "l").Result), "r1", "another tool is unaffected");
        Assert.AreEqual(2, metrics.Count(options.AgentName, GuardrailTelemetry.Names.ToolBudget, "empty_streak"));
        Assert.AreEqual("answer", run.Text);
    }

    [TestMethod]
    public async Task EmptyResultStreak_DoesNotCountResultsThatCarryData()
    {
        var count = AIFunctionFactory.Create((string groupBy) => new { rows = new[] { new { label = groupBy, count = 1 } }, total = 1 }, ToolNames.KGAnalytics.CountEntities, "Count.");
        var model = new ScriptedModel((call, _, _) => call < 6 ? Call($"c{call}", ToolNames.KGAnalytics.CountEntities, new() { ["groupBy"] = $"g{call}" }) : Text("answer"));

        var run = await RunAsync(BuildAgent(model, Options(), [count]), "many counts");

        Assert.IsFalse(run.Results.Any(r => Raw(r.Result).Contains("\"blocked\"")), "six successful aggregations are legitimate");
    }

    // ── i. Playbooks (Agent Skills): instructions, not data ─────────────

    static AgentSkillsProvider TestSkills() => AgentPlaybooks.CreateSkillsProvider(AgentPlaybooks.Ask)!;

    static Dictionary<string, object?> Skill(string name) => new() { ["skillName"] = name };

    [TestMethod]
    public async Task Skills_AreAdvertisedInThePrompt_AndOnlyLoadSkillIsOffered()
    {
        var model = new ScriptedModel((_, _, _) => Text("hi"));
        var lookup = AIFunctionFactory.Create((int n) => $"r{n}", "lookup", "Lookup.");

        await RunAsync(BuildAgent(model, Options(), [lookup], contextProviders: [TestSkills()]), "hello");

        var options = model.Options[0]!;
        CollectionAssert.AreEquivalent(
            new[] { "lookup", AgentSkillsProvider.LoadSkillToolName },
            options.Tools!.Select(t => t.Name).ToList(),
            "no playbook has resources or scripts, so those two skill tools are hidden"
        );
        StringAssert.Contains(options.Instructions, "PLAYBOOKS");
        foreach (var playbook in AgentPlaybooks.For(AgentPlaybooks.Ask))
        {
            StringAssert.Contains(options.Instructions, $"<name>{playbook.Name}</name>");
            Assert.IsFalse(options.Instructions!.Contains(playbook.Instructions[..40]), "only the name and description are in the prompt; the body is loaded on demand");
        }
        Assert.IsFalse(options.Instructions!.Contains("run_skill_script"), "the default skills prompt (resources, scripts) is replaced by ours");
    }

    [TestMethod]
    public async Task LoadSkill_ReturnsThePlaybook_WithoutApproval_AndIsNotATurnEnder()
    {
        var model = new ScriptedModel((call, _, _) => call == 0 ? Call("s1", AgentSkillsProvider.LoadSkillToolName, Skill("charts")) : Text("done"));

        var run = await RunAsync(BuildAgent(model, Options(), [], contextProviders: [TestSkills()]), "chart please");

        var result = run.Results.Single(r => r.CallId == "s1");
        StringAssert.Contains(Raw(result.Result), "count_entities", "the charts playbook body came back");
        Assert.IsFalse(run.Updates.SelectMany(u => u.Contents).Any(c => c.GetType().Name.Contains("Approval")), "an approval request would hang the AG-UI turn: the browser cannot answer it");
        Assert.AreEqual(2, model.Calls.Count, "the model continues after loading");
        Assert.AreEqual("done", run.Text);
    }

    [TestMethod]
    public async Task LoadSkill_IsNotCountedAgainstTheToolBudget_AndNeverRefused()
    {
        var invoked = 0;
        var lookup = AIFunctionFactory.Create(
            (int n) =>
            {
                Interlocked.Increment(ref invoked);
                return $"r{n}";
            },
            "lookup",
            "Lookup."
        );
        // Three playbook loads, then data calls up to a hard limit of 2.
        var names = AgentPlaybooks.For(AgentPlaybooks.Ask).Select(p => p.Name).Take(3).ToList();
        var model = new ScriptedModel(
            (call, _, _) =>
                call < 3 ? Call($"s{call}", AgentSkillsProvider.LoadSkillToolName, Skill(names[call]))
                : call < 5 ? Call($"c{call}", "lookup", new() { ["n"] = call })
                : Text("answer")
        );
        var metrics = new GuardrailMetrics();
        var options = Options();

        var run = await RunAsync(BuildAgent(model, options, [lookup], softWarnAt: 1, hardLimit: 2, contextProviders: [TestSkills()]), "go");

        Assert.AreEqual(2, invoked, "both data calls ran: three skill loads did not spend the budget of 2");
        Assert.IsFalse(run.Results.Any(r => Raw(r.Result).Contains("budget exceeded")));
        Assert.AreEqual("answer", run.Text);
        Assert.AreEqual(3, metrics.Count(options.AgentName, GuardrailTelemetry.Names.Skill, "loaded"));
    }

    [TestMethod]
    public async Task LoadSkill_Twice_InOneTurn_IsAnsweredWithAPointer_NotTheTextAgain()
    {
        var model = new ScriptedModel((call, _, _) => call < 2 ? Call($"s{call}", AgentSkillsProvider.LoadSkillToolName, Skill("charts")) : Text("done"));
        var metrics = new GuardrailMetrics();
        var options = Options();

        var run = await RunAsync(BuildAgent(model, options, [], contextProviders: [TestSkills()]), "chart");

        StringAssert.Contains(Raw(run.Results[0].Result), "count_entities");
        var second = Raw(run.Results[1].Result);
        StringAssert.Contains(second, "already loaded");
        Assert.IsFalse(second.Contains("count_entities"), "the playbook is not repeated");
        Assert.AreEqual(1, metrics.Count(options.AgentName, GuardrailTelemetry.Names.RepeatCall, "skill_already_loaded"));
    }

    [TestMethod]
    public async Task SkillText_IsNeverLinkEvidence_NowOrOnALaterTurn()
    {
        // A skill whose text mentions a pageId and a wiki URL. Neither may become "returned by a tool".
        var skill = new AgentInlineSkill("demo", "Demo skill.", "Example: [Yoda](/graph-explorer/452890), see https://starwars.fandom.com/wiki/Yoda");
        var provider = new AgentSkillsProvider([skill], new AgentSkillsProviderOptions { DisableLoadSkillApproval = true }, null);
        const string answer = "See [Yoda](/graph-explorer/452890) and [Yoda](https://starwars.fandom.com/wiki/Yoda).";
        var model = new ScriptedModel((call, _, _) => call == 0 ? Call("s1", AgentSkillsProvider.LoadSkillToolName, Skill("demo")) : Text(answer));

        // The question must not name the entity itself: a wiki link for a title the USER typed is accepted by design.
        var run = await RunAsync(BuildAgent(model, Options(), [], contextProviders: [provider]), "who is the old green master?");

        Assert.AreEqual("See Yoda and Yoda.", run.Text, "ids and URLs that only a playbook mentioned are unverified");

        // Second turn: the client re-posts the skill call and its result as history.
        var history = new List<ChatMessage>
        {
            new(ChatRole.User, "who is the old green master?"),
            new(ChatRole.Assistant, [new FunctionCallContent("s1", AgentSkillsProvider.LoadSkillToolName, Skill("demo"))]),
            new(ChatRole.Tool, [new FunctionResultContent("s1", Raw(run.Results[0].Result))]),
            new(ChatRole.Assistant, "I could not verify that."),
            new(ChatRole.User, "again?"),
        };
        var replay = await RunAsync(BuildAgent(new ScriptedModel((_, _, _) => Text(answer)), Options(), [], contextProviders: [provider]), history);

        Assert.AreEqual("See Yoda and Yoda.", replay.Text, "replayed playbook text is not evidence either");
    }

    [TestMethod]
    public async Task LoadSkill_DoesNotMakeARenderExpected()
    {
        // Ask-style agent: a turn that only loaded a playbook and then answered in text is still a
        // conversational turn — loading instructions is not "a data tool was called".
        var renderTools = new ComponentToolkit().AsAIFunctions(JsonSerializerOptions.Web);
        var model = new ScriptedModel((call, _, _) => call == 0 ? Call("s1", AgentSkillsProvider.LoadSkillToolName, Skill("charts")) : Text("Ask me for a chart of anything."));

        var run = await RunAsync(BuildAgent(model, Options(AssistantTextMode.Buffered, expectRender: true), [.. renderTools], contextProviders: [TestSkills()]), "[PREFER: auto] what can you do?");

        Assert.AreEqual(2, model.Calls.Count, "no corrective render follow-up");
        Assert.AreEqual("Ask me for a chart of anything.", run.Text);
    }

    // ── j. A render ends the turn (Ask) ─────────────────────────────────

    [TestMethod]
    public async Task EndTurnAfterRender_NoModelCallAfterTheRender_AndNoRecapRender()
    {
        var search = AIFunctionFactory.Create((string query) => new[] { new { pageId = 100, name = "Yoda" } }, "search_entities", "Search.");
        var renderTools = new ComponentToolkit().AsAIFunctions(JsonSerializerOptions.Web);
        var model = new ScriptedModel(
            (call, _, _) =>
                call switch
                {
                    0 => Call("c0", "search_entities", new() { ["query"] = "Yoda" }),
                    1 => Call(
                        "g",
                        ToolNames.Component.RenderGraph,
                        new()
                        {
                            ["rootEntityId"] = 100,
                            ["rootEntityName"] = "Yoda",
                            ["title"] = "Yoda",
                            ["labels"] = JsonSerializer.SerializeToElement(new[] { "master_of" }),
                        }
                    ),
                    // What the model used to do next: recap the graph in markdown.
                    _ => Call("m", ToolNames.Component.RenderMarkdown, new() { ["title"] = "Recap", ["sections"] = JsonSerializer.SerializeToElement(new[] { new { heading = "h", content = "c" } }) }),
                }
        );

        var run = await RunAsync(BuildAgent(model, Options(AssistantTextMode.Buffered, expectRender: true, endTurnAfterRender: true), [search, .. renderTools]), "[PREFER: graph] yoda");

        Assert.AreEqual(2, model.Calls.Count, "the render is the answer: no third model call, so no recap and no empty closing reply");
        Assert.IsTrue(run.Results.Any(r => r.CallId == "g"));
        Assert.IsFalse(run.Results.Any(r => r.CallId == "m"));
    }

    [TestMethod]
    public async Task EndTurnAfterRender_TwoRendersIssuedTogether_BothRun()
    {
        var renderTools = new ComponentToolkit().AsAIFunctions(JsonSerializerOptions.Web);
        var model = new ScriptedModel(
            (call, _, _) =>
                call == 0
                    ? Calls([
                        ("a", ToolNames.Component.RenderAurebesh, new() { ["title"] = "A", ["text"] = "hello" }),
                        ("m", ToolNames.Component.RenderMarkdown, new() { ["title"] = "M", ["sections"] = JsonSerializer.SerializeToElement(new[] { new { heading = "h", content = "c" } }) }),
                    ])
                    : Text("")
        );

        var run = await RunAsync(
            BuildAgent(model, Options(AssistantTextMode.Buffered, expectRender: true, endTurnAfterRender: true), [.. renderTools]),
            "[PREFER: auto] write hello in aurebesh and explain"
        );

        Assert.AreEqual(1, model.Calls.Count);
        Assert.AreEqual(2, run.Results.Count(r => !Raw(r.Result).Contains("\"blocked\"")), "renders issued in the same step are one answer");
    }

    [TestMethod]
    public async Task EndTurnAfterRender_ABlockedRenderDoesNotEndTheTurn()
    {
        // render_graph on an id no tool returned is rejected (ADR-014); the model must get to correct it.
        var search = AIFunctionFactory.Create((string query) => new[] { new { pageId = 100, name = "Yoda" } }, "search_entities", "Search.");
        var renderTools = new ComponentToolkit().AsAIFunctions(JsonSerializerOptions.Web);
        Dictionary<string, object?> Graph(int id) =>
            new()
            {
                ["rootEntityId"] = id,
                ["rootEntityName"] = "Yoda",
                ["title"] = "Yoda",
                ["labels"] = JsonSerializer.SerializeToElement(new[] { "master_of" }),
            };
        var model = new ScriptedModel(
            (call, _, _) =>
                call switch
                {
                    0 => Call("bad", ToolNames.Component.RenderGraph, Graph(999)),
                    1 => Call("c1", "search_entities", new() { ["query"] = "Yoda" }),
                    _ => Call("good", ToolNames.Component.RenderGraph, Graph(100)),
                }
        );

        var run = await RunAsync(BuildAgent(model, Options(AssistantTextMode.Buffered, expectRender: true, endTurnAfterRender: true), [search, .. renderTools]), "[PREFER: graph] yoda");

        Assert.AreEqual(3, model.Calls.Count, "rejected render → lookup → corrected render, which ends the turn");
        StringAssert.Contains(Raw(run.Results.Single(r => r.CallId == "bad").Result), "\"blocked\":true");
        Assert.AreEqual(100, JsonDocument.Parse(Raw(run.Results.Single(r => r.CallId == "good").Result)).RootElement.GetProperty("rootEntityId").GetInt32());
    }

    // ── k. Render arguments the model can fix: one corrected call ───────

    [TestMethod]
    public async Task RenderArgumentError_GetsOneCorrectedCall_ThenRenders()
    {
        var renderTools = new ComponentToolkit().AsAIFunctions(JsonSerializerOptions.Web);
        var series = JsonSerializer.SerializeToElement(new[] { new { name = "Battles", data = new[] { 3, 2 } } });
        var model = new ScriptedModel(
            (call, _, _) =>
                call switch
                {
                    // No category names at all: nothing to draw the values against.
                    0 => Call(
                        "bad",
                        ToolNames.Component.RenderChart,
                        new()
                        {
                            ["chartType"] = "Bar",
                            ["title"] = "t",
                            ["series"] = series,
                        }
                    ),
                    _ => Call(
                        "good",
                        ToolNames.Component.RenderChart,
                        new()
                        {
                            ["chartType"] = "Bar",
                            ["title"] = "t",
                            ["series"] = series,
                            ["xAxisLabels"] = JsonSerializer.SerializeToElement(new[] { "A", "B" }),
                        }
                    ),
                }
        );
        var metrics = new GuardrailMetrics();
        var options = Options(AssistantTextMode.Buffered, expectRender: true, endTurnAfterRender: true);

        var run = await RunAsync(BuildAgent(model, options, [.. renderTools]), "[PREFER: chart] battles");

        var rejected = JsonDocument.Parse(Raw(run.Results.Single(r => r.CallId == "bad").Result)).RootElement;
        Assert.IsTrue(rejected.GetProperty("blocked").GetBoolean(), "the page must not draw an empty chart from the rejected call");
        StringAssert.Contains(rejected.GetProperty("message").GetString(), "xAxisLabels", "the message names the exact fix");
        var chart = JsonSerializer.Deserialize<ChartDescriptor>(Raw(run.Results.Single(r => r.CallId == "good").Result), JsonSerializerOptions.Web)!;
        CollectionAssert.AreEqual(new[] { "A", "B" }, chart.XAxisLabels, "the corrected call is not blocked as a duplicate render");
        Assert.AreEqual(2, model.Calls.Count);
        Assert.AreEqual(1, metrics.Count(options.AgentName, GuardrailTelemetry.Names.ToolBudget, "render_rejected"));
    }

    [TestMethod]
    public async Task RenderArgumentError_Twice_EndsTheTurn_RatherThanLooping()
    {
        var renderTools = new ComponentToolkit().AsAIFunctions(JsonSerializerOptions.Web);
        var model = new ScriptedModel((call, _, _) => Call($"bad{call}", ToolNames.Component.RenderChart, new() { ["chartType"] = "Bar", ["title"] = "t" }));

        var run = await RunAsync(BuildAgent(model, Options(AssistantTextMode.Buffered, expectRender: true, endTurnAfterRender: true), [.. renderTools]), "[PREFER: chart] battles");

        Assert.AreEqual(2, model.Calls.Count, "one correction per render tool per turn");
        Assert.IsTrue(run.Results.All(r => Raw(r.Result).Contains("\"blocked\":true")));
    }

    // ── l. Follow-up turns carry what the conversation already resolved ──

    static List<ChatMessage> YodaHistory(string followUp) =>
        [
            new(ChatRole.User, "[CONTINUITY: Both] [PREFER: auto] who is Yoda?"),
            new(
                ChatRole.Assistant,
                [new FunctionCallContent("h1", ToolNames.GraphRAG.SearchEntities, new Dictionary<string, object?> { ["names"] = JsonSerializer.SerializeToElement(new[] { "Yoda" }) })]
            ),
            // As AG-UI replays it: a string holding JSON text.
            new(
                ChatRole.Tool,
                [
                    new FunctionResultContent(
                        "h1",
                        """{"results":[{"name":"Yoda","matches":[{"pageId":452890,"name":"Yoda","type":"Character","continuity":"Canon"},{"pageId":331,"name":"Yoda/Legends","type":"Character","continuity":"Legends"}]}]}"""
                    ),
                ]
            ),
            new(ChatRole.Assistant, [new FunctionCallContent("h2", AgentSkillsProvider.LoadSkillToolName, Skill("charts"))]),
            new(ChatRole.Tool, [new FunctionResultContent("h2", "<name>charts</name>")]),
            new(ChatRole.User, followUp),
        ];

    [TestMethod]
    public async Task FollowUpTurn_GetsAContextNote_WithTheResolvedEntities_AfterTheQuestion()
    {
        var model = new ScriptedModel((_, _, _) => Text("ok"));
        var metrics = new GuardrailMetrics();
        var options = Options();

        await RunAsync(BuildAgent(model, options, []), YodaHistory("[CONTINUITY: Both] [PREFER: auto] where was he born?"));

        var seen = model.Calls[0];
        var note = seen[^1];
        Assert.AreEqual(ChatRole.System, note.Role, "the note follows the new question, where the model reads it last");
        StringAssert.Contains(note.Text, "Yoda = pageId 452890 (Character, Canon)");
        Assert.IsFalse(note.Text.Contains("331"), "only what each name resolved TO (the top match), not every candidate");
        StringAssert.Contains(note.Text, "Do not call search_entities for it again");
        StringAssert.Contains(note.Text, "Playbooks already loaded earlier");
        StringAssert.Contains(note.Text, "charts");
        Assert.AreEqual(1, metrics.Count(options.AgentName, GuardrailTelemetry.Names.Input, "context_note"));
    }

    [TestMethod]
    public void ContextNote_DropsEntitiesOfTheOtherContinuity_WhenTheSiteFilterChanged()
    {
        // Turn 1 ran unfiltered and resolved the Canon Yoda; the user then switched the site to Legends.
        var note = ConversationHints.Build(YodaHistory("[CONTINUITY: Legends] [PREFER: auto] where was he born?"));

        Assert.IsFalse(note!.Contains("452890"), "a Canon pageId under a Legends filter would take the answer out of the filter by id");
        StringAssert.Contains(note, "Playbooks already loaded", "what is not continuity-bound is still carried");

        StringAssert.Contains(ConversationHints.Build(YodaHistory("[CONTINUITY: Canon] [PREFER: auto] where was he born?")), "Yoda = pageId 452890");
        StringAssert.Contains(ConversationHints.Build(YodaHistory("[CONTINUITY: Both] [PREFER: auto] where was he born?")), "Yoda = pageId 452890");
    }

    [TestMethod]
    public async Task FirstTurn_HasNoContextNote()
    {
        var model = new ScriptedModel((_, _, _) => Text("ok"));

        await RunAsync(BuildAgent(model, Options(), []), "[CONTINUITY: Both] [PREFER: auto] who is Yoda?");

        Assert.IsFalse(model.Calls[0].Any(m => m.Role == ChatRole.System), "nothing to carry over on a first turn");
    }

    [TestMethod]
    public void ConversationHints_ReadEntitiesFromSearchDetailsAndRenderRoots_MostRecentLast()
    {
        var history = YodaHistory("next");
        history.InsertRange(
            history.Count - 1,
            [
                new ChatMessage(
                    ChatRole.Assistant,
                    [new FunctionCallContent("h3", ToolNames.GraphRAG.GetEntityDetails, new Dictionary<string, object?> { ["entityIds"] = JsonSerializer.SerializeToElement(new[] { 452390 }) })]
                ),
                new ChatMessage(
                    ChatRole.Tool,
                    [
                        new FunctionResultContent(
                            "h3",
                            JsonSerializer.SerializeToElement(
                                new
                                {
                                    entities = new[]
                                    {
                                        new
                                        {
                                            pageId = 452390,
                                            name = "Anakin Skywalker",
                                            type = "Character",
                                            continuity = "Canon",
                                        },
                                    },
                                }
                            )
                        ),
                    ]
                ),
                new ChatMessage(
                    ChatRole.Assistant,
                    [
                        new FunctionCallContent(
                            "h4",
                            ToolNames.Component.RenderFamilyTree,
                            new Dictionary<string, object?>
                            {
                                ["rootEntityId"] = 452217,
                                ["rootEntityName"] = "Luke Skywalker",
                                ["title"] = "t",
                            }
                        ),
                    ]
                ),
                new ChatMessage(ChatRole.Tool, [new FunctionResultContent("h4", "{}")]),
            ]
        );

        var (entities, skills) = ConversationHints.Read(history);

        CollectionAssert.AreEqual(new long[] { 452890, 452390, 452217 }, entities.Select(e => e.PageId).ToList());
        Assert.AreEqual("Luke Skywalker", entities[^1].Name);
        CollectionAssert.AreEqual(new[] { "charts" }, skills);
        Assert.IsNull(ConversationHints.Build([new ChatMessage(ChatRole.User, "hello")]));
    }

    // =====================================================================
    // Kit
    // =====================================================================

    /// <summary>Options with a unique agent name so metric assertions are isolated from parallel test classes.</summary>
    static AgentGuardrailOptions Options(AssistantTextMode mode = AssistantTextMode.Streamed, bool expectRender = false, bool endTurnAfterRender = false) =>
        new()
        {
            AgentName = "test-" + Guid.NewGuid().ToString("N"),
            TextMode = mode,
            ExpectRender = expectRender,
            EndTurnAfterRender = endTurnAfterRender,
        };

    /// <summary>Same layering as AskAIAgent / CopilotAgent Build().</summary>
    static AIAgent BuildAgent(
        IChatClient model,
        AgentGuardrailOptions options,
        IList<AITool> tools,
        int softWarnAt = 10,
        int hardLimit = 15,
        IEnumerable<AIContextProvider>? contextProviders = null,
        bool honourIterationLimit = false
    )
    {
        var chatClient = new ChatClientBuilder(model)
            .UseAgentPlaybookTools()
            .UseFunctionInvocation(configure: c =>
            {
                c.MaximumIterationsPerRequest = 12;
                c.AllowConcurrentInvocation = true;
                c.IncludeDetailedErrors = true;
            })
            .UseOutputGuardrails(options, NullLogger.Instance)
            .Build();
        return chatClient
            .AsAIAgent(
                new ChatClientAgentOptions
                {
                    ChatOptions = new ChatOptions { Instructions = "test", Tools = tools },
                    UseProvidedChatClientAsIs = true,
                    AIContextProviders = contextProviders,
                }
            )
            .AsBuilder()
            .UseAgentGuardrails(options, NullLogger.Instance)
            .UseToolCallBudget(softWarnAt, hardLimit, NullLogger.Instance, iterationLimit: honourIterationLimit ? 12 : null)
            .Build();
    }

    sealed record Run(string Text, List<FunctionResultContent> Results, List<AgentResponseUpdate> Updates);

    Task<Run> RunAsync(AIAgent agent, string prompt, bool streaming = true) => RunAsync(agent, [new ChatMessage(ChatRole.User, prompt)], streaming);

    async Task<Run> RunAsync(AIAgent agent, IList<ChatMessage> messages, bool streaming = true)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cts.CancelAfter(TimeSpan.FromSeconds(30));
        var updates = new List<AgentResponseUpdate>();
        if (streaming)
        {
            await foreach (var update in agent.RunStreamingAsync(messages, cancellationToken: cts.Token))
            {
                updates.Add(update);
                await Task.Yield(); // consume like a real client: every pull resumes on the consumer's context
            }
            var contents = updates.SelectMany(u => u.Contents).ToList();
            return new Run(string.Concat(contents.OfType<TextContent>().Select(t => t.Text)), [.. contents.OfType<FunctionResultContent>()], updates);
        }

        var response = await agent.RunAsync(messages, cancellationToken: cts.Token);
        var all = response.Messages.SelectMany(m => m.Contents).ToList();
        return new Run(string.Concat(all.OfType<TextContent>().Select(t => t.Text)), [.. all.OfType<FunctionResultContent>()], updates);
    }

    static string Raw(object? result) =>
        result switch
        {
            null => "",
            string s => s,
            JsonElement e => e.GetRawText(),
            _ => JsonSerializer.Serialize(result),
        };

    static List<ChatResponseUpdate> Text(string text, int pieces = 2)
    {
        var id = "msg_" + Guid.NewGuid().ToString("N")[..8];
        var updates = new List<ChatResponseUpdate>();
        var size = Math.Max(1, (int)Math.Ceiling(text.Length / (double)pieces));
        for (var i = 0; i < text.Length; i += size)
            updates.Add(new ChatResponseUpdate(ChatRole.Assistant, text.Substring(i, Math.Min(size, text.Length - i))) { MessageId = id });
        updates.Add(
            new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                MessageId = id,
                FinishReason = ChatFinishReason.Stop,
            }
        );
        return updates;
    }

    static List<ChatResponseUpdate> Call(string callId, string name, Dictionary<string, object?> args) => Calls([(callId, name, args)]);

    static List<ChatResponseUpdate> Calls(IEnumerable<(string CallId, string Name, Dictionary<string, object?> Args)> calls) =>
        [
            new(ChatRole.Assistant, [.. calls.Select(c => (AIContent)new FunctionCallContent(c.CallId, c.Name, c.Args))])
            {
                MessageId = "msg_" + Guid.NewGuid().ToString("N")[..8],
                FinishReason = ChatFinishReason.ToolCalls,
            },
        ];

    /// <summary>Scripted "model": each call returns updates chosen by (callIndex, messages, options); records every call.</summary>
    sealed class ScriptedModel(Func<int, IReadOnlyList<ChatMessage>, ChatOptions?, IEnumerable<ChatResponseUpdate>> script) : IChatClient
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
            int index;
            lock (_gate)
            {
                index = Calls.Count;
                Calls.Add(snapshot);
                Options.Add(options);
            }
            foreach (var update in script(index, snapshot, options))
            {
                cancellationToken.ThrowIfCancellationRequested();
                await Task.Yield();
                yield return update;
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

        public void Dispose() { }
    }

    /// <summary>Captures <c>starwars.guardrail.events</c> measurements; query by the test's unique agent name.</summary>
    sealed class GuardrailMetrics : IDisposable
    {
        readonly MeterListener _listener = new();
        readonly ConcurrentBag<(string Agent, string Guardrail, string Outcome)> _events = [];

        public GuardrailMetrics()
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == GuardrailTelemetry.MeterName)
                    listener.EnableMeasurementEvents(instrument);
            };
            _listener.SetMeasurementEventCallback<long>(
                (_, _, tags, _) =>
                {
                    string agent = "",
                        guardrail = "",
                        outcome = "";
                    foreach (var tag in tags)
                    {
                        switch (tag.Key)
                        {
                            case "agent":
                                agent = tag.Value?.ToString() ?? "";
                                break;
                            case "guardrail":
                                guardrail = tag.Value?.ToString() ?? "";
                                break;
                            case "outcome":
                                outcome = tag.Value?.ToString() ?? "";
                                break;
                        }
                    }
                    _events.Add((agent, guardrail, outcome));
                }
            );
            _listener.Start();
        }

        public int Count(string agent, string guardrail, string? outcome = null) => _events.Count(e => e.Agent == agent && e.Guardrail == guardrail && (outcome is null || e.Outcome == outcome));

        public void Dispose() => _listener.Dispose();
    }
}
