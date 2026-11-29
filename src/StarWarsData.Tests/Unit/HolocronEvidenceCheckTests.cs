using MongoDB.Bson;
using StarWarsData.ApiService.Features.Holocron;
using StarWarsData.Models.Entities;
using StarWarsData.Services.AI.Agents.Holocron;

namespace StarWarsData.Tests.Unit;

/// <summary>
/// The evidence-based staleness rule (issue #69, <see cref="HolocronEvidenceCheck"/>): an
/// enrichment is stale only when the text its evidence quotes is gone from the current page,
/// never because an unrelated part of either endpoint page was edited.
/// </summary>
[TestClass]
[TestCategory(TestTiers.Unit)]
public class HolocronEvidenceCheckTests
{
    static readonly DateTime Created = new(2026, 5, 18, 18, 0, 0, DateTimeKind.Utc);
    static readonly DateTime Before = Created.AddDays(-30);
    static readonly DateTime After = Created.AddDays(30);

    const string MaulMarkdown =
        "**Maul** was a [Force-sensitive](https://starwars.fandom.com/wiki/Force-sensitive \"Force-sensitive\") "
        + "[Dathomirian](https://starwars.fandom.com/wiki/Dathomirian \"Dathomirian\") [Zabrak](https://starwars.fandom.com/wiki/Zabrak_(species) \"Zabrak (species)\") male.\n\n"
        + "[Born](https://starwars.fandom.com/wiki/Reproduction \"Reproduction\") in [54 BBY](https://starwars.fandom.com/wiki/54_BBY \"54 BBY\"), the boy who would be dubbed Darth Maul[1] grew up on Dathomir.";

    static readonly Dictionary<string, EvidenceChunkState> NoChunks = new();

    static EnrichmentEvidence Ev(string excerpt, int sourcePageId = 452307, string? chunkId = null, string? chunkHash = null) =>
        new()
        {
            SourcePageId = sourcePageId,
            ChunkId = chunkId,
            ChunkContentHash = chunkHash,
            Excerpt = excerpt,
        };

    static Dictionary<int, EvidencePageState> Page(DateTime? lastModified, string markdown = MaulMarkdown, int pageId = 452307) =>
        new() { [pageId] = new EvidencePageState(pageId, lastModified, HolocronEvidenceCheck.Normalize(markdown)) };

    // ── Normalisation and matching ─────────────────────────────────────────

    [TestMethod]
    public void Normalize_KeepsLinkTextAndDropsMarkupPunctuationCaseAndCitations()
    {
        var n = HolocronEvidenceCheck.Normalize(MaulMarkdown);
        Assert.Contains(" maul was a force sensitive dathomirian zabrak male ", n);
        Assert.Contains(" the boy who would be dubbed darth maul grew up ", n, "the [1] citation marker is dropped");
        Assert.DoesNotContain("fandom", n, "link targets are dropped");
    }

    [TestMethod]
    public void Normalize_FoldsDiacriticsAndHtmlEntities() => Assert.AreEqual(" padme amidala s ship ", HolocronEvidenceCheck.Normalize("Padmé&nbsp;<b>Amidala</b>&#39;s ship"));

    [TestMethod]
    public void Coverage_VerbatimPlainTextExcerpt_IsFull() =>
        Assert.AreEqual(1.0, HolocronEvidenceCheck.Coverage("Maul was a Force-sensitive Dathomirian Zabrak male", HolocronEvidenceCheck.Normalize(MaulMarkdown)));

    [TestMethod]
    public void Coverage_TrailingEllipsisWithCutWord_MatchesThePrefix() =>
        // "Darth..." is cut mid-phrase; the word next to the ellipsis is not required.
        Assert.AreEqual(1.0, HolocronEvidenceCheck.Coverage("In 54 BBY, the boy who would be dubbed Darth...", HolocronEvidenceCheck.Normalize(MaulMarkdown)));

    [TestMethod]
    public void Coverage_InternalEllipsis_RequiresEachFragment()
    {
        var text = HolocronEvidenceCheck.Normalize(MaulMarkdown);
        Assert.AreEqual(1.0, HolocronEvidenceCheck.Coverage("Maul was a Force-sensitive … grew up on Dathomir", text));
        Assert.IsLessThan(HolocronEvidenceCheck.CoverageThreshold, HolocronEvidenceCheck.Coverage("Maul was a Force-sensitive … trained on Mustafar by Vader", text)!.Value);
    }

    [TestMethod]
    public void Coverage_OneWordCopyEdit_StillAboveThreshold()
    {
        // Wiki typo fix / light copy-edit inside a long sentence shouldn't count as a change.
        var text = HolocronEvidenceCheck.Normalize("A Naboo Resistance base was established in the Naboo training canyon after the start of the Invasion of Naboo in 32 BBY.");
        var coverage = HolocronEvidenceCheck.Coverage("A Naboo Resistance base was was established in the Naboo training canyon after the start of the Invasion of Naboo in 32 BBY", text);
        Assert.IsGreaterThanOrEqualTo(HolocronEvidenceCheck.CoverageThreshold, coverage!.Value);
    }

    [TestMethod]
    public void Coverage_RewrittenSentence_FallsBelowThreshold()
    {
        // Real prod case: Maul's lead sentence lost "known simply as the Shadow during the Imperial Era".
        var coverage = HolocronEvidenceCheck.Coverage(
            "Maul, known simply as the Shadow during the Imperial Era, was a Force-sensitive Dathomirian Zabrak male",
            HolocronEvidenceCheck.Normalize(MaulMarkdown)
        );
        Assert.IsLessThan(HolocronEvidenceCheck.CoverageThreshold, coverage!.Value);
    }

    [TestMethod]
    public void Coverage_EmptyExcerpt_IsNull() => Assert.IsNull(HolocronEvidenceCheck.Coverage("  ... ", HolocronEvidenceCheck.Normalize(MaulMarkdown)));

    // ── Per-item verdicts ──────────────────────────────────────────────────

    [TestMethod]
    public void CheckItem_ChunkStillHasRecordedHash_HoldsWithoutReadingThePage()
    {
        var chunks = new Dictionary<string, EvidenceChunkState> { ["c1"] = new("c1", 452307, "h1") };
        var pagesWithoutText = new Dictionary<int, EvidencePageState> { [452307] = new(452307, After, null) };
        var ev = Ev("anything at all", chunkId: "c1", chunkHash: "h1");

        Assert.IsFalse(HolocronEvidenceCheck.NeedsPageText(ev, Created, chunks, pagesWithoutText));
        Assert.AreEqual(EvidenceVerdict.Holds, HolocronEvidenceCheck.CheckItem(ev, Created, chunks, pagesWithoutText));
    }

    [TestMethod]
    public void CheckItem_PageNotEditedSinceCreation_Holds_EvenIfTheExcerptWasParaphrased()
    {
        var pages = Page(Before);
        var ev = Ev("Maul was a red-skinned Sith from Dathomir"); // never verbatim on the page
        Assert.IsFalse(HolocronEvidenceCheck.NeedsPageText(ev, Created, NoChunks, pages));
        Assert.AreEqual(EvidenceVerdict.Holds, HolocronEvidenceCheck.CheckItem(ev, Created, NoChunks, pages));
    }

    [TestMethod]
    public void CheckItem_CitedChunkGoneButExcerptStillOnEditedPage_Holds()
    {
        // The wiki sync deletes a changed page's chunks; the chunk id is gone but the text isn't.
        var pages = Page(After);
        var ev = Ev("Maul was a Force-sensitive Dathomirian Zabrak male", chunkId: "69c5edeb3318b209a1e03b49", chunkHash: "old");
        Assert.IsTrue(HolocronEvidenceCheck.NeedsPageText(ev, Created, NoChunks, pages));
        Assert.AreEqual(EvidenceVerdict.Holds, HolocronEvidenceCheck.CheckItem(ev, Created, NoChunks, pages));
    }

    [TestMethod]
    public void CheckItem_EditedPageNoLongerHasExcerpt_Changed() =>
        Assert.AreEqual(EvidenceVerdict.Changed, HolocronEvidenceCheck.CheckItem(Ev("Maul was trained on Mustafar by Count Dooku in secret"), Created, NoChunks, Page(After)));

    [TestMethod]
    public void CheckItem_SourcePageGoneFromRawPages_SourceDeleted() =>
        Assert.AreEqual(EvidenceVerdict.SourceDeleted, HolocronEvidenceCheck.CheckItem(Ev("whatever", sourcePageId: 999), Created, NoChunks, Page(After)));

    [TestMethod]
    public void CheckItem_NoPageReference_Unverifiable() =>
        Assert.AreEqual(EvidenceVerdict.Unverifiable, HolocronEvidenceCheck.CheckItem(Ev("whatever", sourcePageId: 0, chunkId: "gone"), Created, NoChunks, Page(After)));

    [TestMethod]
    public void CheckItem_NoSourcePageId_UsesTheCitedChunksPage()
    {
        var chunks = new Dictionary<string, EvidenceChunkState> { ["c1"] = new("c1", 452307, "h-new") };
        var ev = Ev("Maul was trained on Mustafar by Count Dooku in secret", sourcePageId: 0, chunkId: "c1", chunkHash: "h-old");
        Assert.AreEqual(EvidenceVerdict.Changed, HolocronEvidenceCheck.CheckItem(ev, Created, chunks, Page(After)));
    }

    [TestMethod]
    public void CheckItem_QuotesTheInfobox_HoldsAgainstLabelValueLines()
    {
        var doc = new BsonDocument
        {
            { "content", "Some article." },
            {
                "infobox",
                new BsonDocument(
                    "Data",
                    new BsonArray
                    {
                        new BsonDocument
                        {
                            { "Label", "Titles" },
                            {
                                "Values",
                                new BsonArray { "Bright Hope" }
                            },
                        },
                    }
                )
            },
        };
        var pages = new Dictionary<int, EvidencePageState> { [1] = new(1, After, HolocronEvidenceCheck.Normalize(HolocronStalenessService.PageText(doc))) };
        Assert.AreEqual(EvidenceVerdict.Holds, HolocronEvidenceCheck.CheckItem(Ev("Titles: Bright Hope", sourcePageId: 1), Created, NoChunks, pages));
    }

    // ── Combining items ────────────────────────────────────────────────────

    [TestMethod]
    public void Combine_AnyItemHolds_Holds() =>
        // The real Maul `homeworld` Dathomir enrichment: the lead sentence was rewritten, the 54 BBY quote wasn't.
        Assert.AreEqual(
            EvidenceVerdict.Holds,
            HolocronEvidenceCheck.Check(
                [Ev("Maul, known simply as the Shadow during the Imperial Era, was a Force-sensitive Dathomirian Zabrak male"), Ev("In 54 BBY, the boy who would be dubbed Darth...")],
                Created,
                NoChunks,
                Page(After)
            )
        );

    [TestMethod]
    public void Combine_ChangedBeatsSourceDeletedBeatsUnverifiable()
    {
        Assert.AreEqual(EvidenceVerdict.Changed, HolocronEvidenceCheck.Combine([EvidenceVerdict.SourceDeleted, EvidenceVerdict.Changed, EvidenceVerdict.Unverifiable]));
        Assert.AreEqual(EvidenceVerdict.SourceDeleted, HolocronEvidenceCheck.Combine([EvidenceVerdict.Unverifiable, EvidenceVerdict.SourceDeleted]));
        Assert.AreEqual(EvidenceVerdict.Unverifiable, HolocronEvidenceCheck.Combine([]));
    }

    // ── Sweep decision ─────────────────────────────────────────────────────

    [TestMethod]
    public void SweepReason_OrphanWinsOverEvidence() =>
        Assert.AreEqual(HolocronStaleReasons.EndpointDeleted, HolocronEvidenceCheck.SweepReason(false, HolocronStaleReasons.EndpointDeleted, EvidenceVerdict.Holds));

    [TestMethod]
    public void SweepReason_OnlyPositiveEvidenceFailureFlips()
    {
        Assert.AreEqual(HolocronStaleReasons.EvidenceChanged, HolocronEvidenceCheck.SweepReason(true, HolocronStaleReasons.PageDeleted, EvidenceVerdict.Changed));
        Assert.AreEqual(HolocronStaleReasons.EvidenceSourceDeleted, HolocronEvidenceCheck.SweepReason(true, HolocronStaleReasons.PageDeleted, EvidenceVerdict.SourceDeleted));
        Assert.IsNull(HolocronEvidenceCheck.SweepReason(true, HolocronStaleReasons.PageDeleted, EvidenceVerdict.Holds));
        Assert.IsNull(HolocronEvidenceCheck.SweepReason(true, HolocronStaleReasons.PageDeleted, EvidenceVerdict.Unverifiable));
    }

    // ── Reactivation ───────────────────────────────────────────────────────

    [TestMethod]
    public void ReactivationBlocker_HoldingEvidenceOnLiveTarget_Reactivates() => Assert.IsNull(HolocronEvidenceCheck.ReactivationBlocker(true, false, false, EvidenceVerdict.Holds));

    [TestMethod]
    public void ReactivationBlocker_NeverReactivatesSupersededReplacedOrOrphaned()
    {
        Assert.AreEqual("superseded", HolocronEvidenceCheck.ReactivationBlocker(true, false, true, EvidenceVerdict.Holds));
        Assert.AreEqual("replaced_by_newer", HolocronEvidenceCheck.ReactivationBlocker(true, true, false, EvidenceVerdict.Holds));
        Assert.AreEqual("orphaned", HolocronEvidenceCheck.ReactivationBlocker(false, false, false, EvidenceVerdict.Holds));
    }

    [TestMethod]
    public void ReactivationBlocker_EvidenceThatDoesNotHold_StaysStale()
    {
        Assert.AreEqual(HolocronStaleReasons.EvidenceChanged, HolocronEvidenceCheck.ReactivationBlocker(true, false, false, EvidenceVerdict.Changed));
        Assert.AreEqual(HolocronStaleReasons.EvidenceSourceDeleted, HolocronEvidenceCheck.ReactivationBlocker(true, false, false, EvidenceVerdict.SourceDeleted));
        Assert.AreEqual("unverifiable", HolocronEvidenceCheck.ReactivationBlocker(true, false, false, EvidenceVerdict.Unverifiable));
    }

    [TestMethod]
    public void ReplacedByNewer_OlderRowsOfTheSameTargetAreReplaced_RejectedDoesNotCount()
    {
        var key = HolocronEvidenceCheck.EdgeTargetKey(1, 2, "Homeworld", EnrichmentOperation.Annotate);
        var replaced = HolocronEvidenceCheck.ReplacedByNewer([
            ("old", key, Created, EnrichmentStatus.Stale),
            ("new", key, After, EnrichmentStatus.Active),
            ("rejected-newest", key, After.AddDays(1), EnrichmentStatus.Rejected),
            ("only", HolocronEvidenceCheck.NodeTargetKey(1, "Titles"), Created, EnrichmentStatus.Stale),
        ]);
        CollectionAssert.AreEquivalent(new[] { "old" }, replaced.ToArray());
    }

    [TestMethod]
    public void EdgeTargetKey_DifferentOperationsOnTheSameEdgeCoexist() =>
        // Prod has Annotate + FillGap pairs on the same (from, to, label); neither replaces the other.
        Assert.AreNotEqual(
            HolocronEvidenceCheck.EdgeTargetKey(1, 2, "affiliated_with", EnrichmentOperation.Annotate),
            HolocronEvidenceCheck.EdgeTargetKey(1, 2, "affiliated_with", EnrichmentOperation.FillGap)
        );

    // ── Holocron Log: reasons of events written before the fix ─────────────

    [TestMethod]
    public void LegacyStaleReason_RecoversTheReasonFromOldSummaries()
    {
        Assert.AreEqual("content_changed", HolocronController.LegacyStaleReason("Edge enrichment `homeworld` (452307→452591) marked stale: content_changed."));
        Assert.AreEqual("endpoint_deleted", HolocronController.LegacyStaleReason("Edge enrichment `x` (1→2) marked stale: endpoint_deleted."));
        Assert.IsNull(HolocronController.LegacyStaleReason("Holocron daily pass complete."));
    }
}
