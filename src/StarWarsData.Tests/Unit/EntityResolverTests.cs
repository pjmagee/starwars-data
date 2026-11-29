using System.Text.RegularExpressions;
using MongoDB.Bson;
using StarWarsData.Models.Entities;
using StarWarsData.Models.Queries;
using StarWarsData.Services;
using StarWarsData.Services.KnowledgeGraph;

namespace StarWarsData.Tests.Unit;

/// <summary>
/// Ranking logic of the agent's entity resolver (spec 046 FR-4). The candidate sets mirror
/// real <c>kg.nodes</c> rows from starwars-dev — names, types, continuities and edge degrees —
/// including the four lookups the old "regex, sort alphabetically, limit" search got wrong:
/// Yoda, Leia Organa, Count Dooku and Jedi Order.
/// </summary>
[TestClass]
[TestCategory(TestTiers.Unit)]
public class EntityResolverTests
{
    static EntityCandidate Node(int id, string name, string type = "Character", Continuity continuity = Continuity.Canon, Realm realm = Realm.Starwars, params string[] aliases) =>
        new(id, name, type, continuity, realm, aliases.Length > 0 ? aliases : [StripSuffix(name)]);

    static string StripSuffix(string name) => name.EndsWith("/Legends", StringComparison.Ordinal) ? name[..^"/Legends".Length] : name;

    static List<RankedEntity> Rank(string query, IEnumerable<(EntityCandidate Node, int Degree)> nodes, Continuity? continuity = null, Realm? realm = null, Dictionary<int, int>? anchors = null)
    {
        var list = nodes.ToList();
        return EntityResolver.Rank(EntityResolver.Parse(query), list.Select(n => n.Node), list.ToDictionary(n => n.Node.PageId, n => n.Degree), continuity, realm, anchors);
    }

    // ── Normalisation ────────────────────────────────────────────────────

    [TestMethod]
    [DataRow("Padmé Amidala", "padme amidala")]
    [DataRow("  Obi-Wan   Kenobi ", "obi wan kenobi")]
    [DataRow("C-3PO", "c 3po")]
    [DataRow("Leia Organa's sparring partner", "leia organas sparring partner")]
    [DataRow("\"Backstabber\"", "backstabber")]
    [DataRow("Jedi Order/Legends", "jedi order/legends")]
    public void Fold_NormalisesCaseDiacriticsAndPunctuation(string input, string expected) => Assert.AreEqual(expected, EntityResolver.Fold(input));

    [TestMethod]
    [DataRow("count dooku", "dooku")]
    [DataRow("jedi master yoda", "yoda")]
    [DataRow("the jedi order", "jedi order")]
    [DataRow("grand admiral thrawn", "thrawn")]
    [DataRow("darth vader", "vader")]
    [DataRow("emperor", "emperor")] // never strips the last word
    [DataRow("yoda", "yoda")]
    public void StripHonorifics_DropsLeadingTitlesOnly(string folded, string expected) => Assert.AreEqual(expected, EntityResolver.StripHonorifics(folded));

    [TestMethod]
    public void StripQualifier_And_ContinuitySuffix()
    {
        Assert.AreEqual("ahsoka", EntityResolver.StripQualifier("ahsoka (novel)"));
        Assert.AreEqual("ahsoka", EntityResolver.StripQualifier("ahsoka"));
        Assert.AreEqual("jedi order", EntityResolver.StripContinuitySuffix("jedi order/legends"));
        Assert.AreEqual("jedi order", EntityResolver.Parse("Jedi Order/Legends").Folded, "a /Legends suffix typed by the user is not part of the name");
    }

    // ── Classification rungs ─────────────────────────────────────────────

    [TestMethod]
    [DataRow("Yoda", "Yoda", EntityMatchKind.ExactName)]
    [DataRow("yoda", "Yoda", EntityMatchKind.ExactName)]
    [DataRow("Padme Amidala", "Padmé Amidala", EntityMatchKind.ExactName)]
    [DataRow("c3po", "C-3PO", EntityMatchKind.ExactName)]
    [DataRow("obi wan kenobi", "Obi-Wan Kenobi", EntityMatchKind.ExactName)]
    [DataRow("Jedi Order", "Jedi Order/Legends", EntityMatchKind.ExactAlias)]
    [DataRow("Count Dooku", "Dooku", EntityMatchKind.ExactSansHonorific)]
    [DataRow("General Grievous", "Grievous/Legends", EntityMatchKind.ExactSansHonorific)]
    [DataRow("Ahsoka", "Ahsoka (novel)", EntityMatchKind.ExactSansQualifier)]
    [DataRow("Yoda", "Yoda Yogurt", EntityMatchKind.Prefix)]
    [DataRow("Leia Organa", "Leia Skywalker Organa Solo", EntityMatchKind.AllWords)]
    [DataRow("Yoda", "Unidentified human Jedi (Yoda)", EntityMatchKind.AllWords)]
    [DataRow("Leia Organa", "Leia Organa's sparring partner", EntityMatchKind.Partial)]
    [DataRow("Skywalk", "Luke Skywalker", EntityMatchKind.Partial)]
    public void Classify_AssignsTheExpectedRung(string query, string name, EntityMatchKind expected)
    {
        var match = EntityResolver.Classify(EntityResolver.Parse(query), Node(1, name));
        Assert.IsNotNull(match, $"'{name}' should match '{query}'");
        Assert.AreEqual(expected, match.Value.Kind);
    }

    [TestMethod]
    public void Classify_ReturnsNullWhenNothingMatches()
    {
        Assert.IsNull(EntityResolver.Classify(EntityResolver.Parse("Yoda"), Node(1, "Mace Windu")));
        Assert.IsNull(EntityResolver.Classify(EntityResolver.Parse(""), Node(1, "Yoda")));
    }

    [TestMethod]
    public void Classify_UsesInfoboxAliases()
    {
        var anakin = Node(452390, "Anakin Skywalker", aliases: ["Anakin Skywalker", "Darth Vader"]);
        var match = EntityResolver.Classify(EntityResolver.Parse("Darth Vader"), anakin);
        Assert.AreEqual(EntityMatchKind.ExactAlias, match!.Value.Kind);
        Assert.AreEqual("Darth Vader", match.Value.Alias);
    }

    [TestMethod]
    public void Classify_TitleFragmentIsNotAnAlias()
    {
        // The TV episode "Leia Organa - A Princess, A General, A Mentor" stores its title split
        // over two infobox lines. "Leia Organa" there is a piece of the page name, not an alias.
        var episode = Node(648069, "Leia Organa - A Princess, A General, A Mentor", "TelevisionEpisode", Continuity.Unknown, Realm.Real, "Leia Organa", "A Princess, A General, A Mentor");
        var match = EntityResolver.Classify(EntityResolver.Parse("Leia Organa"), episode);
        Assert.AreEqual(EntityMatchKind.Prefix, match!.Value.Kind);
    }

    // ── The four known-bad lookups ───────────────────────────────────────

    [TestMethod]
    public void Yoda_ResolvesToYoda_NotThePlaceholderPage()
    {
        // Alphabetical order used to put the placeholder first.
        var ranked = Rank(
            "Yoda",
            [
                (Node(900001, "Unidentified human Jedi (Yoda)"), 2),
                (Node(665208, "Rescue of Yoda", "Mission"), 16),
                (Node(331, "Yoda/Legends", continuity: Continuity.Legends), 20),
                (Node(452890, "Yoda"), 222),
                (Node(705294, "Yoda Yogurt", "Food"), 1),
            ]
        );

        Assert.AreEqual("Yoda", ranked[0].Candidate.Name);
        Assert.AreEqual(EntityMatchKind.ExactName, ranked[0].Match);
        Assert.AreEqual("Yoda/Legends", ranked[1].Candidate.Name, "the Legends twin is the second-best answer");
        Assert.AreEqual("Unidentified human Jedi (Yoda)", ranked[^1].Candidate.Name, "placeholder pages rank last");
    }

    [TestMethod]
    public void LeiaOrgana_ResolvesToLeiaSkywalkerOrganaSolo_ByWordsAndPopularity()
    {
        // Canon-only candidate set, no anchor evidence: the hub entity must still beat the
        // trivia pages that merely start with the query.
        var ranked = Rank(
            "Leia Organa",
            [
                (Node(579242, "Leia Organa's sparring partner"), 1),
                (Node(591479, "Leia Organa's ship", "IndividualShip"), 6),
                (Node(442294, "Wedding of Han Solo and Leia Organa", "Event"), 23),
                (Node(452428, "Leia Skywalker Organa Solo"), 190),
                (Node(581034, "Unidentified Imperial Navy Trooper (Leia Organa)"), 2),
            ],
            continuity: Continuity.Canon
        );

        Assert.AreEqual("Leia Skywalker Organa Solo", ranked[0].Candidate.Name);
    }

    [TestMethod]
    public void LeiaOrgana_WithAnchorEvidence_IsAnAliasMatch_AndCanonComesFirst()
    {
        var canon = Node(452428, "Leia Skywalker Organa Solo");
        var legends = Node(342, "Leia Organa Solo/Legends", continuity: Continuity.Legends);
        var ranked = Rank("Leia Organa", [(Node(579242, "Leia Organa's sparring partner"), 1), (legends, 227), (canon, 190)], anchors: new() { [452428] = 142, [342] = 95 });

        Assert.AreEqual(452428, ranked[0].Candidate.PageId);
        Assert.AreEqual(EntityMatchKind.ExactAlias, ranked[0].Match);
        Assert.AreEqual(342, ranked[1].Candidate.PageId);
    }

    [TestMethod]
    public void CountDooku_ResolvesToDooku_ByDroppingTheTitle()
    {
        // The old search returned nothing: no node name contains "Count Dooku" except ships and comics.
        var ranked = Rank(
            "Count Dooku",
            [
                (Node(612246, "Age of Republic - Count Dooku 1", "ComicBook", Continuity.Unknown, Realm.Real), 13),
                (Node(507803, "Count Dooku's frigate", "IndividualShip"), 5),
                (Node(396979, "Bron Dooku", continuity: Continuity.Legends), 4),
                (Node(288, "Dooku/Legends", continuity: Continuity.Legends, aliases: ["Dooku", "Darth Tyranus"]), 67),
                (Node(452893, "Dooku", aliases: ["Dooku", "Darth Tyranus"]), 254),
            ]
        );

        Assert.AreEqual(452893, ranked[0].Candidate.PageId);
        Assert.AreEqual(EntityMatchKind.ExactSansHonorific, ranked[0].Match);
        Assert.AreEqual(288, ranked[1].Candidate.PageId);
    }

    [TestMethod]
    public void JediOrder_ResolvesToJediOrder_NotABookWhoseTitleContainsIt()
    {
        var ranked = Rank(
            "Jedi Order",
            [
                (Node(11111, "After Order 66: The Empire's War on the Jedi Order", "IU_media"), 3),
                (Node(29383, "New Jedi Order", "Religion", Continuity.Legends), 759),
                (Node(978, "Jedi Order/Legends", "Religion", Continuity.Legends), 55),
                (Node(452741, "Jedi Order", "Religion"), 5928),
            ]
        );

        Assert.AreEqual(452741, ranked[0].Candidate.PageId);
        Assert.AreEqual(978, ranked[1].Candidate.PageId);
    }

    // ── Aliases from link anchor text ────────────────────────────────────

    [TestMethod]
    public void AnchorText_ResolvesANameTheTargetPageNeverCarries()
    {
        // "Rebel Alliance" is not in the name or titles of "Alliance to Restore the Republic";
        // it is the link text on 17 Canon / 381 Legends edges pointing at it.
        var ranked = Rank(
            "Rebel Alliance",
            [
                (Node(473968, "Rebel Alliance Navy", "Military_unit"), 293),
                (Node(170598, "Rebel Alliance Starfighter Corps", "Military_unit"), 107),
                (Node(321, "Alliance to Restore the Republic/Legends", "Government", Continuity.Legends), 437),
                (Node(452545, "Alliance to Restore the Republic", "Government"), 6578),
            ],
            anchors: new() { [321] = 381, [452545] = 17 }
        );

        Assert.AreEqual(452545, ranked[0].Candidate.PageId);
        Assert.AreEqual(EntityMatchKind.ExactAlias, ranked[0].Match);
        Assert.AreEqual("Rebel Alliance", ranked[0].MatchedAlias);
        Assert.AreEqual(321, ranked[1].Candidate.PageId);
        StringAssert.Contains(EntityResolver.Disambiguator(ranked[0]), "aka Rebel Alliance");
    }

    [TestMethod]
    public void AnchorStrength_GrowsWithUsage_AndASingleStrayLinkIsWeak()
    {
        Assert.AreEqual(0, EntityResolver.AnchorStrength(0));
        Assert.IsTrue(EntityResolver.AnchorStrength(1) < EntityResolver.AnchorStrength(5));
        Assert.IsTrue(EntityResolver.AnchorStrength(5) < EntityResolver.AnchorStrength(10));
        Assert.AreEqual(1.0, EntityResolver.AnchorStrength(10), 1e-9);
        Assert.AreEqual(1.0, EntityResolver.AnchorStrength(5000), 1e-9);

        // One stray link must not outrank a true exact-name match of similar popularity.
        var ranked = Rank("Maul", [(Node(1, "Maul"), 80), (Node(2, "Savage Opress"), 80)], anchors: new() { [2] = 1 });
        Assert.AreEqual(1, ranked[0].Candidate.PageId);
    }

    // ── Canon / Legends twins ────────────────────────────────────────────

    [TestMethod]
    public void CanonTwin_IsPromotedAboveItsLegendsPage_WhenUnfiltered()
    {
        // "Separatists" is an anchor alias of the LEGENDS Confederacy only. Its Canon twin does
        // not match the query at all but is the same subject, so Canon-first applies.
        var legends = Node(216, "Confederacy of Independent Systems/Legends", "Government", Continuity.Legends);
        var canon = Node(452575, "Confederacy of Independent Systems", "Government");
        var ranked = Rank("Separatists", [(legends, 32), (canon, 3912), (Node(130478, "Onderon separatists", "Organization", Continuity.Legends), 19)], anchors: new() { [216] = 12 });

        Assert.AreEqual(452575, ranked[0].Candidate.PageId);
        Assert.AreEqual(216, ranked[1].Candidate.PageId);
    }

    [TestMethod]
    public void CanonTwin_IsNotPromoted_WhenAContinuityFilterIsActive()
    {
        var legends = Node(216, "Confederacy of Independent Systems/Legends", "Government", Continuity.Legends);
        var canon = Node(452575, "Confederacy of Independent Systems", "Government");
        var ranked = Rank("Separatists", [(legends, 32), (canon, 3912)], continuity: Continuity.Legends, anchors: new() { [216] = 12 });

        Assert.AreEqual(1, ranked.Count, "the unmatched Canon twin must not appear under a Legends filter");
        Assert.AreEqual(216, ranked[0].Candidate.PageId);
    }

    [TestMethod]
    public void IsCanonTwin_RecognisesRenamedTwins_ButNotUnrelatedPages()
    {
        var legendsLeia = Node(342, "Leia Organa Solo/Legends", continuity: Continuity.Legends);
        Assert.IsTrue(EntityResolver.IsCanonTwin(legendsLeia, Node(452428, "Leia Skywalker Organa Solo")));
        Assert.IsFalse(EntityResolver.IsCanonTwin(legendsLeia, Node(452394, "Han Solo")));
        Assert.IsFalse(EntityResolver.IsCanonTwin(legendsLeia, Node(1, "Leia Skywalker Organa Solo", "Event")), "a twin has the same type");

        var legendsPalpatine = Node(126, "Palpatine/Legends", continuity: Continuity.Legends, aliases: ["Palpatine", "Darth Sidious"]);
        Assert.IsTrue(EntityResolver.IsCanonTwin(legendsPalpatine, Node(452582, "Darth Sidious", aliases: ["Darth Sidious", "Sheev Palpatine"])), "alias cross-reference");
    }

    // ── Popularity, type and realm tie-breaks ────────────────────────────

    [TestMethod]
    public void PopularHubBeatsAnObscurePageThatOnlyAddsAQualifier()
    {
        // "Leia (The Star Wars)" is a 5-edge draft-script character; "Leia" means the princess.
        var ranked = Rank("Leia", [(Node(429075, "Leia (The Star Wars)", continuity: Continuity.Legends), 5), (Node(452428, "Leia Skywalker Organa Solo"), 190)]);
        Assert.AreEqual(452428, ranked[0].Candidate.PageId);
    }

    [TestMethod]
    public void ExactNameBeatsAMorePopularPartialMatch()
    {
        var ranked = Rank("Maul", [(Node(1, "Maul: Lockdown", "Book", Continuity.Unknown, Realm.Real), 400), (Node(2, "Darth Maul's lightsaber", "Weapon"), 900), (Node(452307, "Maul"), 83)]);
        Assert.AreEqual(452307, ranked[0].Candidate.PageId);
    }

    [TestMethod]
    public void InUniverseEntityBeatsRealWorldMediaOfTheSameName_UnlessRealWorldIsWanted()
    {
        var series = Node(677221, "Star Wars: Ahsoka", "TelevisionSeries", Continuity.Unknown, Realm.Real);
        var character = Node(453246, "Ahsoka Tano");
        var anchors = new Dictionary<int, int> { [677221] = 5 };

        Assert.AreEqual(453246, Rank("Ahsoka", [(series, 56), (character, 231)], anchors: anchors)[0].Candidate.PageId);
        Assert.AreEqual(677221, Rank("Ahsoka", [(series, 56), (character, 231)], realm: Realm.Real, anchors: anchors)[0].Candidate.PageId);
    }

    [TestMethod]
    public void PopularityScore_IsLogarithmicAndCapped()
    {
        Assert.AreEqual(0, EntityResolver.PopularityScore(0));
        Assert.IsTrue(EntityResolver.PopularityScore(10) < EntityResolver.PopularityScore(1000));
        Assert.AreEqual(EntityResolver.PopularityScore(1_000_000), EntityResolver.PopularityScore(100_000_000), "capped");
        Assert.IsTrue(
            EntityResolver.PopularityScore(5000) < EntityResolver.BaseScore(EntityMatchKind.ExactName) - EntityResolver.BaseScore(EntityMatchKind.Prefix),
            "a 5,000-edge hub matched by prefix still cannot outscore an exact name on popularity alone"
        );
    }

    [TestMethod]
    public void Shortlist_KeepsExactRungs_WhenABroadQueryMatchesHundreds()
    {
        var noise = Enumerable.Range(1, 500).Select(i => Node(i, $"Battle of Somewhere {i}", "Battle"));
        var shortlist = EntityResolver.Shortlist(EntityResolver.Parse("Battle"), noise.Append(Node(9999, "Battle", "Event")), 50);

        Assert.AreEqual(50, shortlist.Count);
        Assert.AreEqual(9999, shortlist[0].PageId);
    }

    // ── Presentation ─────────────────────────────────────────────────────

    [TestMethod]
    public void Disambiguator_SaysTypeContinuityYearsAliasesAndConnections()
    {
        var dooku = new EntityCandidate(452893, "Dooku", "Character", Continuity.Canon, Realm.Starwars, ["Dooku", "Darth Tyranus"], StartYear: -102, EndYear: -19);
        var text = EntityResolver.Disambiguator(new RankedEntity(dooku, EntityMatchKind.ExactName, null, 254, 0));
        Assert.AreEqual("Character · Canon · 102 BBY–19 BBY · aka Darth Tyranus · 254 connections", text);
    }

    [TestMethod]
    public void FormatYears_HandlesBbyAbyRealWorldAndOpenRanges()
    {
        Assert.AreEqual("896 BBY–4 ABY", EntityResolver.FormatYears(-896, 4, Realm.Starwars));
        Assert.AreEqual("19 BBY", EntityResolver.FormatYears(-19, -19, Realm.Starwars));
        Assert.AreEqual("from 2015", EntityResolver.FormatYears(2015, null, Realm.Real));
        Assert.AreEqual("until 19 BBY", EntityResolver.FormatYears(null, -19, Realm.Starwars));
        Assert.IsNull(EntityResolver.FormatYears(null, null, Realm.Starwars));
    }

    // ── MongoDB candidate patterns (PCRE-compatible; exercised here with .NET regex) ──

    static bool Matches(string pattern, string input) => Regex.IsMatch(input, pattern, RegexOptions.IgnoreCase);

    [TestMethod]
    public void ExactPattern_AdmitsQualifierAndContinuitySuffix_ButNotLongerNames()
    {
        var pattern = EntityResolver.ExactPattern(EntityResolver.Parse("Padme Amidala"));
        Assert.IsTrue(Matches(pattern, "Padmé Amidala"));
        Assert.IsTrue(Matches(pattern, "Padmé Amidala/Legends"));
        Assert.IsTrue(Matches(pattern, "Padmé Amidala (painting)"));
        Assert.IsFalse(Matches(pattern, "Padmé Amidala's funeral"));

        var withTitle = EntityResolver.ExactPattern(EntityResolver.Parse("Count Dooku"));
        Assert.IsTrue(Matches(withTitle, "Dooku"), "the honorific-free form is an alternative");
        Assert.IsTrue(Matches(withTitle, "Dooku/Legends"));

        Assert.IsTrue(Matches(EntityResolver.ExactPattern(EntityResolver.Parse("c3po")), "C-3PO"));
        Assert.IsTrue(Matches(EntityResolver.ExactPattern(EntityResolver.Parse("obi wan kenobi")), "Obi-Wan Kenobi"));
    }

    [TestMethod]
    public void PrefixAndAllWordsPatterns_MatchOnWordBoundaries()
    {
        var prefix = EntityResolver.PrefixPattern(EntityResolver.Parse("Yoda"));
        Assert.IsTrue(Matches(prefix, "Yoda Yogurt"));
        Assert.IsTrue(Matches(prefix, "Yoda's hut"));
        Assert.IsFalse(Matches(prefix, "Yodaesque"));

        var words = EntityResolver.AllWordsPattern(EntityResolver.Parse("Leia Organa").FoldedWords);
        Assert.IsTrue(Matches(words, "Leia Skywalker Organa Solo"));
        Assert.IsTrue(Matches(words, "Wedding of Han Solo and Leia Organa"));
        Assert.IsFalse(Matches(words, "Leia Skywalker"));
        Assert.IsFalse(Matches(words, "Bail Prestor Organa"));
    }

    [TestMethod]
    public void CandidateFilters_CarryTypeContinuityAndRealmScope()
    {
        var query = EntityResolver.Parse("Yoda");
        foreach (
            var filter in new[]
            {
                EntityResolver.ExactFilter(query, "Character", Continuity.Canon, Realm.Starwars),
                EntityResolver.PrefixFilter(query, "Character", Continuity.Canon, Realm.Starwars),
                EntityResolver.AllWordsFilter(query, "Character", Continuity.Canon, Realm.Starwars),
            }
        )
        {
            Assert.AreEqual("Character", filter["type"].AsString);
            Assert.AreEqual("Canon", filter["continuity"].AsString, "a Canon scope must exclude Legends rows in the query itself");
            CollectionAssert.AreEquivalent(new[] { "Starwars", "Unknown" }, filter["realm"]["$in"].AsBsonArray.Select(v => v.AsString).ToList());
        }

        var unscoped = EntityResolver.ExactFilter(query, null, null, null);
        Assert.IsFalse(unscoped.Contains("continuity"));
        Assert.IsFalse(unscoped.Contains("type"));
        Assert.IsFalse(EntityResolver.ScopeFilter(null, Continuity.Both, null).Contains("continuity"), "Both means no filter");
    }

    [TestMethod]
    public void ToCandidate_ReadsAliasesFromEveryAliasProperty()
    {
        var doc = new BsonDocument
        {
            { "_id", 452893 },
            { "name", "Dooku" },
            { "type", "Character" },
            { "continuity", "Canon" },
            { "realm", "Starwars" },
            { "startYear", -102 },
            {
                "properties",
                new BsonDocument
                {
                    {
                        "Titles",
                        new BsonArray { "Dooku", "Darth Tyranus" }
                    },
                    {
                        "Aliases",
                        new BsonArray { "The Count" }
                    },
                }
            },
        };

        var candidate = EntityResolver.ToCandidate(doc);
        Assert.AreEqual(452893, candidate.PageId);
        Assert.AreEqual(Continuity.Canon, candidate.Continuity);
        Assert.AreEqual(-102, candidate.StartYear);
        Assert.IsNull(candidate.EndYear);
        CollectionAssert.AreEqual(new[] { "Dooku", "Darth Tyranus", "The Count" }, candidate.Aliases.ToList());
    }

    // ── Alternate readings (spec 046 Track D) ────────────────────────────

    [TestMethod]
    [DataRow("Darth Sidious (Emperor Palpatine)", "Darth Sidious", "Emperor Palpatine")]
    [DataRow("  Anakin Skywalker ( Darth Vader ) ", "Anakin Skywalker", "Darth Vader")]
    [DataRow("Ahsoka (novel)", "Ahsoka", "novel")] // split is offered; the caller only uses it when "Ahsoka (novel)" is not itself a name
    public void SplitAlias_SeparatesTheNameFromTheNameInParentheses(string raw, string outer, string inner)
    {
        var split = EntityResolver.SplitAlias(raw);

        Assert.IsNotNull(split);
        Assert.AreEqual(outer, split.Value.Outer);
        Assert.AreEqual(inner, split.Value.Inner);
    }

    [TestMethod]
    [DataRow("Darth Sidious")]
    [DataRow("(Emperor Palpatine)")]
    [DataRow("Sidious ()")]
    [DataRow("Sidious (Palpatine) the Emperor")]
    [DataRow("")]
    [DataRow(null)]
    public void SplitAlias_IsNullWithoutATrailingSecondName(string? raw) => Assert.IsNull(EntityResolver.SplitAlias(raw));

    [TestMethod]
    public void MergeAlternatives_PutsEntitiesBothReadingsFoundFirst()
    {
        // "Darth Sidious (Emperor Palpatine)": the first half names the page exactly, the second
        // reaches the same page through its anchor alias and also drags in the Legends page.
        var sidious = Node(452800, "Darth Sidious");
        var legends = Node(1100, "Palpatine/Legends", continuity: Continuity.Legends);
        var novel = Node(9000, "Darth Sidious (novel)", type: "Book", realm: Realm.Real);
        List<RankedEntity> first = [new(sidious, EntityMatchKind.ExactName, null, 290, 150), new(novel, EntityMatchKind.ExactSansQualifier, null, 4, 60)];
        List<RankedEntity> second = [new(legends, EntityMatchKind.ExactAlias, "Palpatine", 120, 120), new(sidious, EntityMatchKind.ExactAlias, "Emperor Palpatine", 290, 140)];

        var merged = EntityResolver.MergeAlternatives(first, second);

        CollectionAssert.AreEqual(new[] { 452800, 1100, 9000 }, merged.Select(r => r.Candidate.PageId).ToList(), "the entity both names agree on leads; the rest by match kind, then score");
        Assert.AreEqual(3, merged.Count, "no duplicates");
        Assert.AreEqual(0, EntityResolver.MergeAlternatives([], []).Count);
    }

    [TestMethod]
    [DataRow("Skywalkers", false, "skywalker family")]
    [DataRow("the Skywalkers", false, "skywalker family")]
    [DataRow("Skywalker family", true, "skywalker family")]
    [DataRow("Skywalker family tree", true, "skywalker family")]
    [DataRow("The Skywalkers family", true, "skywalkers family")]
    [DataRow("House of Organa", true, "House of organa")]
    [DataRow("House Organa", true, "House of organa")]
    [DataRow("Clan Wren", true, "Clan wren")]
    [DataRow("Skywalker clan", true, "skywalker family")]
    [DataRow("Fetts", false, "fett family")]
    public void ReadAsFamily_OffersTheFamilyPageSpellings(string raw, bool isExplicit, string firstExpectedForm)
    {
        var reading = EntityResolver.ReadAsFamily(raw);

        Assert.IsNotNull(reading, $"'{raw}' names a family");
        Assert.AreEqual(isExplicit, reading.Explicit);
        CollectionAssert.Contains(reading.Forms.ToList(), firstExpectedForm);
    }

    [TestMethod]
    public void ReadAsFamily_BarePlural_AlsoTriesThePluralItself_AndBothStems()
    {
        var fetts = EntityResolver.ReadAsFamily("Fetts")!;
        CollectionAssert.Contains(fetts.Forms.ToList(), "fetts", "the Fett family's page is titled 'Fetts'");
        CollectionAssert.Contains(fetts.Forms.ToList(), "House of fett");

        var plural = EntityResolver.ReadAsFamily("the Skywalkers family")!;
        CollectionAssert.Contains(plural.Forms.ToList(), "skywalker family", "a plural stem is tried in the singular too");
    }

    [TestMethod]
    [DataRow("Yoda")]
    [DataRow("Luke Skywalker")]
    [DataRow("Jedi Order")]
    [DataRow("Boss")] // -ss is not a plural
    [DataRow("Rebel Alliance leaders")] // several words without a family word
    [DataRow("family")]
    [DataRow("")]
    public void ReadAsFamily_IsNullForEverythingElse(string raw) => Assert.IsNull(EntityResolver.ReadAsFamily(raw));

    [TestMethod]
    public void FamilyMemberFilter_SelectsFamilyEdgesIntoTheFamily_ScopedByContinuity()
    {
        static BsonDocument Render(MongoDB.Driver.FilterDefinition<RelationshipEdge> filter) =>
            filter.Render(
                new MongoDB.Driver.RenderArgs<RelationshipEdge>(
                    MongoDB.Bson.Serialization.BsonSerializer.SerializerRegistry.GetSerializer<RelationshipEdge>(),
                    MongoDB.Bson.Serialization.BsonSerializer.SerializerRegistry
                )
            );

        var canon = Render(KnowledgeGraphQueryService.BuildFamilyMemberFilter(524426, Continuity.Canon));
        Assert.AreEqual(524426, canon["toId"].ToInt32());
        Assert.AreEqual("family", canon["label"].AsString);
        Assert.AreEqual("Canon", canon["continuity"].AsString, "one Family page is linked from Canon and Legends characters alike");

        Assert.IsFalse(Render(KnowledgeGraphQueryService.BuildFamilyMemberFilter(524426, null)).Contains("continuity"));
    }

    [TestMethod]
    public void MatchTypeName_MapsEverydayWordsToRealTypes()
    {
        string[] known = ["Character", "CelestialBody", "Organization", "Religion", "Battle", "Military_unit", "IndividualShip"];

        Assert.AreEqual("Character", KnowledgeGraphQueryService.MatchTypeName("character", known).Type);
        Assert.AreEqual("Battle", KnowledgeGraphQueryService.MatchTypeName("Battles", known).Type);

        var planet = KnowledgeGraphQueryService.MatchTypeName("Planet", known);
        Assert.AreEqual("CelestialBody", planet.Type);
        StringAssert.Contains(planet.Note, "CelestialBody");

        var unknown = KnowledgeGraphQueryService.MatchTypeName("Ship class", known);
        Assert.IsNull(unknown.Type);
        StringAssert.Contains(unknown.Note, "not an entity type");

        var close = KnowledgeGraphQueryService.MatchTypeName("Military", known);
        Assert.IsNull(close.Type);
        CollectionAssert.Contains(close.Closest, "Military_unit");
    }
}
