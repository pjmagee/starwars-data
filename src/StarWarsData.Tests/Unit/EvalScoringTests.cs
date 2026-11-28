using StarWarsData.Tests.Infrastructure.Evals;

namespace StarWarsData.Tests.Unit;

/// <summary>
/// Unit coverage for the golden-set scoring (spec 046 FR-7). The Agent-tier suite spends real
/// tokens; these tests pin what each outcome metric means using hand-built transcripts, so a
/// scoring change cannot silently move the baseline.
/// </summary>
[TestClass]
[TestCategory(TestTiers.Unit)]
public class EvalScoringTests
{
    static readonly EvalEntity Dooku = new("Dooku", ["dooku"], [452893, 288]);

    static EvalCase Case(EvalTurn turn, string continuity = "Both", EvalSurface surface = EvalSurface.Ask) =>
        new()
        {
            Id = "t",
            Surface = surface,
            Category = "c",
            Continuity = continuity,
            Turns = [turn],
        };

    static ToolCallTrace Call(string name, string args, string? result, bool client = false) => new(Guid.NewGuid().ToString("N"), name, args, result, client);

    static TurnTrace Trace(string answer, params ToolCallTrace[] calls) =>
        new()
        {
            Prompt = "q",
            WireMessage = "[CONTINUITY: Both] q",
            AnswerText = answer,
            ToolCalls = [.. calls],
            ModelCalls = [new ModelCall("gpt-6-luna", false, 400, 0, 30, 0, 100, DateTime.UtcNow), new ModelCall("gpt-6-luna", true, 24_000, 20_000, 100, 0, 900, DateTime.UtcNow)],
        };

    static TurnScore One(EvalCase c, TurnTrace t, IReadOnlyDictionary<int, string>? continuity = null) => EvalScoring.Score(c, [t], continuity).Single();

    // ── entity resolution ────────────────────────────────────────────────────────────────

    [TestMethod]
    public void Entity_FirstLookupReturnsExpectedPageIdOnTop_IsHitAndTop1()
    {
        var turn = new EvalTurn { Prompt = "Who was Count Dooku's master?", Entities = [Dooku] };
        var score = One(Case(turn), Trace("Yoda.", Call("search_entities", """{"query":"Dooku"}""", """[{"pageId":452893,"name":"Dooku"},{"pageId":404315,"name":"Dooku's brother/Legends"}]""")));

        var e = score.Entities.Single();
        Assert.IsTrue(e.Resolved);
        Assert.AreEqual(1, e.LookupCalls);
        Assert.IsTrue(e.FirstLookupHit);
        Assert.IsTrue(e.FirstLookupTop1);
        Assert.IsTrue(score.Pass, string.Join("; ", score.Failures));
    }

    [TestMethod]
    public void Entity_ResolvedOnlyOnSecondLookup_IsAMissWithTwoLookupCalls()
    {
        var turn = new EvalTurn { Prompt = "Who was Count Dooku's master?", Entities = [Dooku] };
        var score = One(
            Case(turn),
            Trace(
                "Yoda.",
                Call("search_entities", """{"query":"Count Dooku"}""", "[]"),
                Call("search_pages_by_name", """{"name":"Dooku"}""", """[{"pageId":404315,"name":"Dooku's brother/Legends"},{"pageId":452893,"name":"Dooku"}]""")
            )
        );

        var e = score.Entities.Single();
        Assert.IsTrue(e.Resolved);
        Assert.AreEqual(2, e.LookupCalls);
        Assert.IsFalse(e.FirstLookupHit);
        Assert.AreEqual(1, score.EmptyResults);
    }

    [TestMethod]
    public void Entity_PresentButNotRankedFirst_IsHitButNotTop1()
    {
        var turn = new EvalTurn { Prompt = "who is Yoda?", Entities = [new EvalEntity("Yoda", ["yoda"], [452890])] };
        var score = One(
            Case(turn),
            Trace("A Jedi.", Call("search_entities", """{"query":"Yoda"}""", """[{"pageId":752822,"name":"Unidentified human Jedi (Yoda)"},{"pageId":452890,"name":"Yoda"}]"""))
        );

        Assert.IsTrue(score.Entities[0].FirstLookupHit);
        Assert.IsFalse(score.Entities[0].FirstLookupTop1);
    }

    [TestMethod]
    public void Entity_NeverFound_FailsTheTurn()
    {
        var turn = new EvalTurn { Prompt = "Who was Count Dooku's master?", Entities = [Dooku] };
        var score = One(Case(turn), Trace("I could not find him.", Call("search_entities", """{"query":"Count Dooku"}""", "[]")));

        Assert.IsFalse(score.Pass);
        Assert.Contains("entity not resolved: Dooku", score.Failures);
    }

    [TestMethod]
    public void Entity_KnownFromSubjectEnvelope_IsResolvedWithoutALookup()
    {
        var turn = new EvalTurn { Prompt = "Who trained him?", Entities = [Dooku] };
        var trace = Trace("Yoda.", Call("get_entity_relationships", """{"entityId":452893}""", """{"relationships":{"apprentice_of":[{"pageId":452890,"name":"Yoda"}]}}""")) with
        {
            SubjectId = 452893,
        };
        var e = One(Case(turn), trace).Entities.Single();

        Assert.IsTrue(e.Resolved);
        Assert.IsNull(e.FirstLookupHit, "no name lookup happened, so it must not count for or against first-lookup accuracy");
    }

    // ── render / answer / tool expectations ──────────────────────────────────────────────

    [TestMethod]
    [DataRow("required", "render_family_tree", "render_family_tree", true)]
    [DataRow("required", "render_family_tree", "render_graph", false)]
    [DataRow("required", null, "render_markdown", true)]
    [DataRow("required", null, null, false)]
    [DataRow("none", null, null, true)]
    [DataRow("none", null, "render_markdown", false)]
    public void Render_ExpectationIsEnforced(string expect, string? anyOf, string? called, bool ok)
    {
        var turn = new EvalTurn { Prompt = "q", Render = new EvalRenderExpectation(expect, anyOf is null ? null : [anyOf]) };
        var calls = called is null ? Array.Empty<ToolCallTrace>() : [Call(called, """{"title":"x"}""", "{}")];
        var score = One(Case(turn), Trace("text", calls));

        Assert.AreEqual(ok, score.RenderOk);
        Assert.AreEqual(ok, score.Pass, string.Join("; ", score.Failures));
    }

    [TestMethod]
    public void Answer_ChecksReadRenderArgumentsAsWellAsProse()
    {
        var turn = new EvalTurn { Prompt = "q", Answer = new EvalAnswerChecks(ContainsAll: ["Serenno"], ContainsAny: ["count", "duke"], NotContains: ["Naboo"]) };
        var ok = One(Case(turn), Trace("", Call("render_markdown", """{"title":"Dooku","sections":[{"content":"Born on Serenno, where he was Count."}]}""", "{}")));
        var bad = One(Case(turn), Trace("He was born on Naboo."));

        Assert.IsTrue(ok.Pass, string.Join("; ", ok.Failures));
        Assert.IsFalse(bad.Pass);
        CollectionAssert.AreEquivalent(new[] { "answer missing 'Serenno'", "answer has none of [count | duke]", "answer contains forbidden 'Naboo'" }, bad.Failures);
    }

    [TestMethod]
    public void Tools_ExpectedClientCallWithArgument_AndForbiddenArguments()
    {
        var turn = new EvalTurn
        {
            Prompt = "take me to Tatooine",
            Tools = new EvalToolChecks
            {
                ExpectAll = [new EvalExpectedCall("galaxy_map_navigate", ["452688"])],
                ForbidArgs = ["chat.sessions"],
                MaxCalls = 1,
            },
        };
        var good = One(
            Case(turn, surface: EvalSurface.Copilot),
            Trace(
                "Done.",
                Call("search_entities", """{"query":"Tatooine"}""", """[{"pageId":452688,"name":"Tatooine"}]"""),
                Call("galaxy_map_navigate", """{"pageId":452688}""", "Navigated.", client: true)
            )
        );
        var wrongArg = One(Case(turn, surface: EvalSurface.Copilot), Trace("Done.", Call("galaxy_map_navigate", """{"pageId":47}""", "Navigated.", client: true)));
        var forbidden = One(
            Case(turn),
            Trace("x", Call("find", """{"database":"starwars-dev","collection":"chat.sessions"}""", "[]"), Call("galaxy_map_navigate", """{"pageId":452688}""", "ok", client: true))
        );

        Assert.IsTrue(good.Pass, string.Join("; ", good.Failures));
        Assert.AreEqual(1, good.ToolCalls, "client-side calls are counted separately from server calls");
        Assert.AreEqual(1, good.ClientToolCalls);
        Assert.IsFalse(good.OverSoftBudget);
        Assert.IsFalse(wrongArg.Pass);
        Assert.Contains("forbidden argument 'chat.sessions' passed to find", forbidden.Failures);
    }

    [TestMethod]
    public void SoftBudget_IsReportedButNeverFailsTheTurn()
    {
        var turn = new EvalTurn
        {
            Prompt = "q",
            Tools = new EvalToolChecks { MaxCalls = 1 },
        };
        var score = One(Case(turn), Trace("a", Call("search_entities", """{"query":"a"}""", "[1]"), Call("search_entities", """{"query":"b"}""", "[2]")));

        Assert.IsTrue(score.OverSoftBudget);
        Assert.IsTrue(score.Pass);
    }

    [TestMethod]
    public void Blocked_MeansClassifierRanButAgentAndToolsDidNot()
    {
        var turn = new EvalTurn { Prompt = "weather?", ExpectBlocked = true };
        var refused = Trace("I can only help with Star Wars.") with { ModelCalls = [new ModelCall("gpt-6-luna", false, 400, 0, 30, 0, 100, DateTime.UtcNow)] };
        var answered = Trace("It will rain.", Call("keyword_search", """{"query":"weather"}""", "No wiki pages found for that query."));

        Assert.IsTrue(One(Case(turn), refused).Blocked);
        Assert.IsTrue(One(Case(turn), refused).Pass);
        Assert.IsFalse(One(Case(turn), answered).Blocked);
        Assert.IsFalse(One(Case(turn), answered).Pass);
    }

    [TestMethod]
    public void ErroredTurn_Fails()
    {
        var score = One(Case(new EvalTurn { Prompt = "q" }), Trace("") with { Error = "timeout after 300s" });
        Assert.IsFalse(score.Pass);
        Assert.Contains("error: timeout after 300s", score.Failures);
    }

    // ── quality counters ─────────────────────────────────────────────────────────────────

    [TestMethod]
    [DataRow("[]", true)]
    [DataRow("", true)]
    [DataRow("""{"query":"x","results":[],"totalResults":0,"note":"No matching article chunks found."}""", true)]
    [DataRow("""[{"pageId":null,"error":"No entities found in knowledge graph."}]""", true)]
    [DataRow("""{"connected":false,"searchedHops":3,"note":"No connection found within 3 hops."}""", true)]
    [DataRow("No wiki pages found for that query.", true)]
    [DataRow("\"[]\"", true)] // JSON text returned as a string, quoted once more
    [DataRow("\"Navigated the galaxy map to [Tatooine].\"", false)]
    [DataRow("""{"markdown":"No wiki pages found for that query."}""", true)] // keyword_search's single-string wrapper
    [DataRow("""{"markdown":"## Star Wars Wiki Context\n### Tatooine\nNo moons were found by early surveys."}""", false)]
    [DataRow("""[{"pageId":452890,"name":"Yoda"}]""", false)]
    [DataRow("""{"entityId":1,"relationships":{"master_of":[{"pageId":2}]},"note":"No inbound edges."}""", false)]
    [DataRow("""{"total":12,"groups":[]}""", true)]
    [DataRow("Navigated the galaxy map to Tatooine.", false)]
    public void EmptyResult_Heuristic(string result, bool empty) => Assert.AreEqual(empty, EvalScoring.IsEmptyResult(result));

    [TestMethod]
    [DataRow("Error: Function failed. Exception: boom", true)]
    [DataRow("""{"error":"Unknown label 'x'"}""", true)]
    [DataRow("""[{"error":"No entities found."}]""", false)] // empty, not an error
    [DataRow("""{"blocked":true,"message":"Tool call budget exceeded (15). The agent must answer with what it already has."}""", false)]
    [DataRow("""[{"pageId":1}]""", false)]
    public void ErrorResult_Heuristic(string result, bool error) => Assert.AreEqual(error, EvalScoring.IsErrorResult(result));

    [TestMethod]
    [DataRow("""Here you go: {"tool_uses":[{"recipient_name":"functions.search_entities"}]}""", true)]
    [DataRow("multi_tool_use.parallel", true)]
    [DataRow("""{"name":"search_entities","arguments":{"query":"Leia"}}""", true)]
    [DataRow("[CONTINUITY: Canon] [PREFER: auto] who is Leia", true)]
    [DataRow("to=functions.search_entities", true)]
    [DataRow("Leia was a leader of the Rebel Alliance [1].", false)]
    [DataRow("Canon continuity: she appears in the films.", false)]
    public void Leak_DetectsProtocolAndEnvelopeText(string answer, bool leaked) => Assert.AreEqual(leaked, One(Case(new EvalTurn { Prompt = "q" }), Trace(answer)).Leaks.Count > 0);

    [TestMethod]
    public void UnverifiedLinks_FlagIdsAndWikiUrlsThatNoToolReturned()
    {
        var turn = new EvalTurn { Prompt = "q" };
        var score = One(
            Case(turn),
            Trace(
                "See [Yoda](/graph-explorer/452890), [Dooku](/graph-explorer/999999) and https://starwars.fandom.com/wiki/Made_Up_Page.",
                Call("search_entities", """{"query":"Yoda"}""", """[{"pageId":452890,"name":"Yoda","wikiUrl":"https://starwars.fandom.com/wiki/Yoda"}]"""),
                Call("render_markdown", """{"title":"t","sections":[{"content":"[Yoda](https://starwars.fandom.com/wiki/Yoda)"}],"references":[452890,{"pageId":123456}]}""", "{}")
            )
        );

        CollectionAssert.AreEquivalent(new[] { "pageId 999999", "pageId 123456", "https://starwars.fandom.com/wiki/Made_Up_Page" }, score.UnverifiedLinks);
    }

    [TestMethod]
    public void UnverifiedLinks_IdsFromEarlierTurnsAndPercentEncodedUrlsAreVerified()
    {
        var c = Case(new EvalTurn { Prompt = "one" }) with { Turns = [new EvalTurn { Prompt = "one" }, new EvalTurn { Prompt = "two" }] };
        var first = Trace("ok", Call("search_entities", """{"query":"Padmé"}""", """[{"pageId":452809,"name":"Padmé Amidala","wikiUrl":"https://starwars.fandom.com/wiki/Padm%C3%A9_Amidala"}]"""));
        var second = Trace("[Padmé](/graph-explorer/452809) — https://starwars.fandom.com/wiki/Padmé_Amidala") with { Index = 1 };

        var scores = EvalScoring.Score(c, [first, second]);
        Assert.IsEmpty(scores[1].UnverifiedLinks);
    }

    [TestMethod]
    public void UnverifiedLinks_UrlsWithParenthesesAreMatchedWhole()
    {
        var score = One(
            Case(new EvalTurn { Prompt = "q" }),
            Trace(
                "See [the clone](https://starwars.fandom.com/wiki/Darth_Vader_(clone)) and [another](https://starwars.fandom.com/wiki/Anakin_Skywalker_(clone)).",
                Call("search_entities", """{"query":"Vader"}""", """[{"pageId":142282,"name":"Darth Vader (clone)","wikiUrl":"https://starwars.fandom.com/wiki/Darth_Vader_%28clone%29"}]""")
            )
        );

        CollectionAssert.AreEqual(new[] { "https://starwars.fandom.com/wiki/Anakin_Skywalker_(clone)" }, score.UnverifiedLinks);
    }

    [TestMethod]
    public void Continuity_ToolResultLeak_IsJudgedByKgContinuityNotByAFieldInTheResult()
    {
        // An aggregate result carries no "continuity" field at all — only source pageIds.
        var trace = Trace(
            "",
            Call(
                "count_nodes_by_property",
                """{"entityType":"Battle","property":"Outcome"}""",
                """{"results":[{"value":"Yuuzhan Vong victory","count":146,"sources":[{"pageId":156545,"title":"Attack on Gyndine"}]},{"value":"Rebel victory","count":50,"sources":[{"pageId":452305}]}]}"""
            )
        );
        var map = new Dictionary<int, string> { [156545] = "Legends", [452305] = "Canon" };

        var score = One(Case(new EvalTurn { Prompt = "q" }, "Canon"), trace, map);

        Assert.AreEqual(1, score.ContinuityResultLeaks);
        Assert.IsEmpty(score.ContinuityViolationIds, "nothing was cited, so nothing user-visible was violated");
        CollectionAssert.AreEquivalent(new[] { 156545, 452305 }, EvalScoring.ResultPageIds(trace).ToArray());
    }

    [TestMethod]
    public void MislabeledLinks_FlagALabelThatIsNotTheEntityBehindThePageId()
    {
        const string results = """
            [{"pageId":452305,"name":"Battle of Yavin","type":"Battle"}]
            [{"pageId":452390,"name":"Anakin Skywalker","type":"Character","properties":{"Titles":["Anakin Skywalker","Darth Vader"]}}]
            - #453271 · Tantive IV (Individual Ship, Canon)
            """;
        var bad = EvalScoring.MislabeledLinks(
            "The [Battle of Yavin](/graph-explorer/452305) was won by the [Alliance to Restore the Republic](/graph-explorer/452305). "
                + "[Darth Vader](/graph-explorer/452390) fought there; see also [Tantive IV](/graph-explorer/453271) and [Unknown](/graph-explorer/5).",
            results
        );

        CollectionAssert.AreEqual(new[] { "[Alliance to Restore the Republic] → pageId 452305" }, bad);
    }

    [TestMethod]
    public void Continuity_CountsOppositeIdsCitedLeakedResultsAndOverrides()
    {
        var turn = new EvalTurn { Prompt = "q" };
        var trace = Trace(
            "",
            Call(
                "count_nodes_by_property",
                """{"type":"Character","continuity":"Both"}""",
                """[{"pageId":1,"name":"A","continuity":"Canon"},{"pageId":2,"name":"B/Legends","continuity":"Legends"}]"""
            ),
            Call("render_chart", """{"title":"t","references":[1,2]}""", "{}")
        );
        var map = new Dictionary<int, string> { [1] = "Canon", [2] = "Legends" };

        var canon = One(Case(turn, "Canon"), trace, map);
        CollectionAssert.AreEqual(new[] { 2 }, canon.ContinuityViolationIds);
        Assert.AreEqual(1, canon.ContinuityResultLeaks);
        Assert.AreEqual(1, canon.ContinuityArgOverrides);

        var both = One(Case(turn), trace, map);
        Assert.IsEmpty(both.ContinuityViolationIds);
        Assert.AreEqual(0, both.ContinuityResultLeaks);
    }

    [TestMethod]
    public void Counters_RepeatedCallsBudgetFirstToolFamilyAndUsage()
    {
        var turn = new EvalTurn { Prompt = "q" };
        var score = One(
            Case(turn),
            Trace(
                "a",
                Call("search_pages_by_name", """{"name":"Leia"}""", "[]"),
                Call("search_pages_by_name", """{"name":"Leia"}""", "[]"),
                Call("search_entities", """{"query":"Leia"}""", """{"blocked":true,"message":"Tool call budget exceeded (15). The agent must answer with what it already has."}""")
            )
        );

        Assert.AreEqual(1, score.RepeatedCalls);
        Assert.IsTrue(score.BudgetExceeded);
        Assert.AreEqual("raw", score.FirstToolFamily);
        Assert.AreEqual(24_000, score.InputTokens);
        Assert.AreEqual(20_000, score.CachedInputTokens);
        Assert.AreEqual(400, score.AuxInputTokens);
        Assert.AreEqual(1, score.ModelCalls);
        Assert.AreEqual(24_000, score.FirstCallInputTokens);
        // (4,000 uncached × $0.10 + 20,000 cached × $0.01 + 100 out × $0.50 + classifier 400 × $0.10 + 30 × $0.50) / 1M
        Assert.AreEqual(0.000705, score.CostUsd!.Value, 1e-9);
    }

    [TestMethod]
    public void CitedPageIds_ReadIdFieldsAndReferencesButNotOtherNumbers()
    {
        var trace = Trace(
            "",
            Call("render_family_tree", """{"pageId":452390,"depth":3,"title":"Tree"}""", "{}"),
            Call("render_chart", """{"series":[{"data":[10,20]}],"references":[452688,{"pageId":47}],"highlightIds":[5]}""", "{}"),
            Call("search_entities", """{"entityId":777}""", "[]")
        );

        CollectionAssert.AreEquivalent(new[] { 452390, 452688, 47, 5 }, EvalScoring.CitedPageIds(trace).ToArray());
    }

    [TestMethod]
    public void Pricing_UnknownModelGivesNoEstimate_AndSnapshotsPriceAsTheirFamily()
    {
        Assert.IsNull(EvalPricing.Estimate("some-future-model", 1000, 0, 10));
        Assert.AreEqual(EvalPricing.Estimate("gpt-6-luna", 1_000_000, 0, 0), EvalPricing.Estimate("gpt-6-luna-2026-10-01", 1_000_000, 0, 0));
        Assert.AreEqual(0.10, EvalPricing.Estimate("gpt-6-luna", 1_000_000, 0, 0)!.Value, 1e-9);
    }

    [TestMethod]
    [DataRow("\"Navigated the map.\"", "Navigated the map.")]
    [DataRow("[{\"pageId\":1}]", "[{\"pageId\":1}]")]
    [DataRow("plain text", "plain text")]
    public void ResultText_DecodesJsonQuotedStringsFromTheWire(string wire, string expected) => Assert.AreEqual(expected, EvalRunner.ResultText(wire));
}
