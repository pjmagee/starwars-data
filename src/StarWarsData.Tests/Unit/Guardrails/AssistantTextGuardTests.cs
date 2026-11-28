using System.Text.Json;
using Microsoft.Extensions.AI;
using StarWarsData.Services.AI.Guardrails;

namespace StarWarsData.Tests.Unit.Guardrails;

/// <summary>
/// <see cref="AssistantTextGuard"/> + <see cref="ProtocolLeakDetector"/> + <see cref="LinkVerifier"/>:
/// the streaming-safe text filter behind the output guardrail (ADR-013). The invariant every
/// test leans on: text returned from <c>Push</c> is final — so a marker or an unverified link
/// must never be released, whatever the chunking.
/// </summary>
[TestClass]
[TestCategory(TestTiers.Unit)]
public class AssistantTextGuardTests
{
    static readonly AITool[] Tools =
    [
        AIFunctionFactory.Create((string query, string? type) => "", "search_entities", "Search."),
        AIFunctionFactory.Create((int[] entityIds) => "", "get_entity_properties", "Properties."),
    ];

    static ProtocolLeakDetector Detector() => new(Tools);

    /// <summary>Feeds <paramref name="text"/> in chunks of <paramref name="chunk"/> characters; returns everything released.</summary>
    static string Stream(string text, int chunk, ProtocolLeakDetector? leaks, LinkVerifier? links, out AssistantTextGuard guard)
    {
        guard = new AssistantTextGuard(leaks, links);
        var released = new System.Text.StringBuilder();
        for (var i = 0; i < text.Length; i += chunk)
            released.Append(guard.Push(text.Substring(i, Math.Min(chunk, text.Length - i))));
        released.Append(guard.Flush());
        return released.ToString();
    }

    // ── Protocol leaks ──────────────────────────────────────────────────

    /// <summary>The real failure from the spec 046 traces: parallel tool calls written as text.</summary>
    const string RealLeak =
        """{"tool_uses":[{"recipient_name":"functions.search_entities","parameters":{"query":"Leia Organa","type":"Character"}},{"recipient_name":"functions.search_entities","parameters":{"query":"Leia"}}]}""";

    [TestMethod]
    [DataRow(RealLeak, "tool_json", DisplayName = "tool_uses JSON (real trace)")]
    [DataRow("Let me look that up.\nmulti_tool_use.parallel({\"tool_uses\":[]})", "tool_syntax", DisplayName = "multi_tool_use.parallel")]
    [DataRow("I'll call functions.search_entities with query Leia", "tool_syntax", DisplayName = "functions.<registered tool>")]
    [DataRow("to=functions.lookup {\"q\":1}", "tool_syntax", DisplayName = "to=functions.")]
    [DataRow("<|channel|>commentary to=search", "special_token", DisplayName = "special token")]
    [DataRow("Sure.\n{\"query\":\"Leia Organa\",\"type\":\"Character\"}", "tool_json", DisplayName = "tool-argument blob on its own line")]
    [DataRow("```json\n{\"name\":\"search_entities\",\"arguments\":{\"query\":\"Yoda\"}}\n```", "tool_json", DisplayName = "serialised function call")]
    [DataRow("Here: {\"tool_calls\": [1]}", "tool_json", DisplayName = "protocol key mid-line")]
    public void Leak_IsDetected_AndNeverReleased_AtAnyChunkSize(string text, string expectedKind)
    {
        foreach (var chunk in new[] { 1, 2, 3, 7, 16, text.Length })
        {
            var released = Stream(text, chunk, Detector(), links: null, out var guard);

            Assert.IsTrue(guard.LeakDetected, $"chunk={chunk}: leak not detected");
            Assert.AreEqual(expectedKind, guard.LeakKind, $"chunk={chunk}");
            foreach (var forbidden in new[] { "tool_uses", "multi_tool_use", "functions.", "<|", "\"query\"", "\"arguments\"", "tool_calls" })
                Assert.DoesNotContain(forbidden, released, $"chunk={chunk}: protocol text reached the user: [{released}]");
        }
    }

    [TestMethod]
    public void Leak_TextBeforeTheMarkerIsKept_TextAfterIsDropped()
    {
        var released = Stream("Let me check the archives.\n" + RealLeak + "\nAnd then more.", 5, Detector(), null, out var guard);

        Assert.IsTrue(guard.LeakDetected);
        Assert.AreEqual("Let me check the archives.", released.TrimEnd());
        Assert.AreEqual("", guard.Push("anything after a leak is dropped too"));
    }

    [TestMethod]
    [DataRow("The hyperdrive malfunctions.search_entities is not a thing.", DisplayName = "word ending in functions.")]
    [DataRow("A droid functions. However, it needs oil.", DisplayName = "prose 'functions.'")]
    [DataRow("It calls functions.unknown_tool sometimes.", DisplayName = "functions.<unregistered>")]
    [DataRow("Use {curly} braces and <tags> and a | pipe.", DisplayName = "braces and angle brackets in prose")]
    [DataRow("Set notation:\n{1, 2, 3}\nis fine.", DisplayName = "non-JSON brace block at line start")]
    [DataRow("Config:\n{\"colour\":\"blue\",\"size\":3}", DisplayName = "JSON whose keys are not tool parameters")]
    [DataRow("He said \"tool_uses\" once, as a phrase.", DisplayName = "protocol word quoted but not a key")]
    [DataRow("Mass < 5 and x <| y", DisplayName = "lone <|")]
    public void OrdinaryText_PassesThroughUnchanged(string text)
    {
        foreach (var chunk in new[] { 1, 4, text.Length })
        {
            var released = Stream(text, chunk, Detector(), links: null, out var guard);

            Assert.IsFalse(guard.LeakDetected, $"chunk={chunk}: false positive ({guard.LeakKind})");
            Assert.AreEqual(text, released, $"chunk={chunk}");
        }
    }

    [TestMethod]
    public void Streaming_HoldsBackOnlyTheUndecidableTail()
    {
        var guard = new AssistantTextGuard(Detector(), links: null);

        // Plain prose is released immediately — the guard does not turn the stream into one blob.
        Assert.AreEqual("Yoda was a Jedi Master", guard.Push("Yoda was a Jedi Master"));
        // "mu" could be the start of "multi_tool_use": held, then released once it is clearly not.
        Assert.AreEqual(" who ", guard.Push(" who mu"));
        Assert.AreEqual("must be remembered.", guard.Push("st be remembered."));
        Assert.AreEqual("", guard.Flush());
        Assert.IsFalse(guard.LeakDetected);
    }

    // ── Links ───────────────────────────────────────────────────────────

    static ToolEvidence Evidence(params object[] toolResults)
    {
        var evidence = new ToolEvidence();
        foreach (var r in toolResults)
            evidence.AddToolResult(JsonSerializer.SerializeToElement(r));
        return evidence;
    }

    static ToolEvidence JediEvidence() =>
        Evidence(
            new object[]
            {
                new
                {
                    pageId = 452164,
                    name = "Obi-Wan Kenobi",
                    wikiUrl = "https://starwars.fandom.com/wiki/Obi-Wan_Kenobi",
                },
                new
                {
                    pageId = 452390,
                    name = "Anakin Skywalker",
                    wikiUrl = "https://starwars.fandom.com/wiki/Anakin_Skywalker",
                },
            },
            new
            {
                fromId = 452164,
                from = "Obi-Wan Kenobi",
                toId = 461839,
                toName = "Qui-Gon Jinn",
                label = "apprentice_of",
            },
            new { title = "Padmé Amidala", imageUrl = "https://static.wikia.nocookie.net/starwars/images/padme.png" }
        );

    [TestMethod]
    public void Links_VerifiedTargets_AreKept()
    {
        const string text =
            "[Obi-Wan Kenobi](/graph-explorer/452164) trained [Anakin Skywalker](/knowledge-graph/nodes/452390); see "
            + "[his master](/graph-explorer/461839), the [wiki](https://starwars.fandom.com/wiki/Obi-Wan_Kenobi), "
            + "[Padmé](https://starwars.fandom.com/wiki/Padm%C3%A9_Amidala), ![img](https://static.wikia.nocookie.net/starwars/images/padme.png) "
            + "and the [Ask page](/ask) or [above](#top).";

        var released = Stream(text, 3, null, new LinkVerifier(JediEvidence()), out var guard);

        Assert.AreEqual(text, released);
        Assert.IsEmpty(guard.LinkChanges);
    }

    [TestMethod]
    public void Links_UnverifiedTargets_AreStrippedToTheirText()
    {
        const string text =
            "[Mace Windu](/graph-explorer/999999) and [Yoda](https://starwars.fandom.com/wiki/Yoda) met at "
            + "[this site](https://evil.example/collect?d=secret), ![pixel](https://evil.example/p.png) [mail](mailto:a@b.c).";

        foreach (var chunk in new[] { 1, 5, text.Length })
        {
            var released = Stream(text, chunk, null, new LinkVerifier(JediEvidence()), out var guard);

            Assert.AreEqual("Mace Windu and Yoda met at this site, pixel mail.", released, $"chunk={chunk}");
            CollectionAssert.AreEqual(
                new[]
                {
                    LinkVerifier.Reasons.UnverifiedPageId,
                    LinkVerifier.Reasons.UnverifiedWikiLink,
                    LinkVerifier.Reasons.UnverifiedExternalLink,
                    LinkVerifier.Reasons.UnverifiedExternalLink,
                    LinkVerifier.Reasons.UnsupportedScheme,
                },
                guard.LinkChanges.Select(c => c.Reason).ToArray(),
                $"chunk={chunk}"
            );
        }
    }

    [TestMethod]
    public void Links_NeverReleaseAnUnverifiedTarget_MidStream()
    {
        var guard = new AssistantTextGuard(null, new LinkVerifier(JediEvidence()));
        var released = new System.Text.StringBuilder();
        foreach (var c in "See [Mace Windu](/graph-explorer/999999) now.")
        {
            released.Append(guard.Push(c.ToString()));
            Assert.DoesNotContain("999999", released.ToString(), "an unverified id was released before the link closed");
            Assert.DoesNotContain("](", released.ToString());
        }
        released.Append(guard.Flush());
        Assert.AreEqual("See Mace Windu now.", released.ToString());
    }

    [TestMethod]
    public void Links_OnePageIdPerEntity_WrongIdIsRepointed_WhenTheNameIsUnambiguous()
    {
        // The Copilot failure mode: Obi-Wan's id copied onto Anakin's link.
        var released = Stream("[Anakin Skywalker](/graph-explorer/452164) and [**Qui-Gon Jinn**](/graph-explorer/452164?tab=x)", 4, null, new LinkVerifier(JediEvidence()), out var guard);

        Assert.AreEqual("[Anakin Skywalker](/graph-explorer/452390) and [**Qui-Gon Jinn**](/graph-explorer/461839?tab=x)", released);
        Assert.IsTrue(guard.LinkChanges.All(c => c.Reason == LinkVerifier.Reasons.MismatchedPageId));
    }

    [TestMethod]
    public void Links_OnePageIdPerEntity_AmbiguousNameIsStripped_DescriptiveTextIsLeftAlone()
    {
        var evidence = Evidence(new object[] { new { pageId = 1, name = "Leia Organa" }, new { pageId = 2, name = "Leia Organa" }, new { pageId = 3, name = "Han Solo" } });

        // "Leia Organa" names two entities (Canon + Legends) and neither is #3 → cannot repoint, so strip.
        Assert.AreEqual("Leia Organa", AssistantTextGuard.Scrub("[Leia Organa](/graph-explorer/3)", null, new LinkVerifier(evidence), out _));
        // Descriptive text is not an entity name → never treated as a mismatch.
        Assert.AreEqual("[the smuggler](/graph-explorer/3)", AssistantTextGuard.Scrub("[the smuggler](/graph-explorer/3)", null, new LinkVerifier(evidence), out _));
        // Routes whose id is not "the entity named by the text" are only checked for existence.
        Assert.AreEqual("[Leia Organa](/galaxy-map/3)", AssistantTextGuard.Scrub("[Leia Organa](/galaxy-map/3)", null, new LinkVerifier(evidence), out _));
    }

    [TestMethod]
    [DataRow("A [bracketed aside] with no link.")]
    [DataRow("Array [1, 2, 3] and (parens).")]
    [DataRow("Unclosed [link text(/graph-explorer/1")]
    [DataRow("Footnote [1]\n\n(see below)")]
    public void Links_BracketsThatAreNotLinks_PassThrough(string text)
    {
        foreach (var chunk in new[] { 1, 6, text.Length })
            Assert.AreEqual(text, Stream(text, chunk, null, new LinkVerifier(JediEvidence()), out _), $"chunk={chunk}");
    }

    // ── Evidence ────────────────────────────────────────────────────────

    [TestMethod]
    public void Evidence_HarvestsIdsAndNames_FromAnyShape_IncludingWireStrings()
    {
        var evidence = new ToolEvidence();
        // A tool result replayed from client history arrives as a string holding JSON text.
        evidence.AddToolResult("""{"root":{"id":7},"nodes":[{"pageId":11,"name":"Tatooine"}],"edges":[{"from":7,"to":11}],"summary":"3 nodes"}""");
        evidence.AddToolResult("Tatooine: pageId 123");
        evidence.AddMessages([
            new ChatMessage(ChatRole.User, "[SUBJECT: Planet #4321 \"Naboo\"] tell me more"),
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c1", JsonSerializer.SerializeToElement(new { rootId = 55, rootName = "Shmi" }))]),
        ]);

        foreach (var id in new long[] { 7, 11, 123, 4321, 55 })
            Assert.IsTrue(evidence.HasId(id), $"id {id} should be known");
        Assert.IsFalse(evidence.HasId(999));
        Assert.IsTrue(evidence.ContainsText("Tatooine"));
        Assert.IsTrue(evidence.IsDefiniteMismatch(55, "Tatooine", out var correct));
        Assert.AreEqual(11, correct);
        Assert.IsFalse(evidence.IsDefiniteMismatch(55, "Shmi", out _));
    }

    // ── Input ───────────────────────────────────────────────────────────

    [TestMethod]
    public void InputSanitizer_StripsInvisibleAndControlCharacters_KeepsOrdinaryTextAndNewlines()
    {
        const string clean = "[CONTINUITY: Canon] Who trained Padmé's son?\n\tAnd why — 😀";
        Assert.AreSame(clean, InputSanitizer.StripInvisible(clean, out var none));
        Assert.AreEqual(0, none);

        // zero-width space, bidi override, BOM, bell, DEL, and a Unicode TAG character (ASCII smuggling)
        var dirty = "Who​ is ‮Yoda﻿?\u0007\u007F" + char.ConvertFromUtf32(0xE0041);
        Assert.AreEqual("Who is Yoda?", InputSanitizer.StripInvisible(dirty, out var removed));
        Assert.AreEqual(6, removed);
    }
}
