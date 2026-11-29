using StarWarsData.Models.Queries;
using StarWarsData.Services;
using StarWarsData.Tests.Infrastructure;

namespace StarWarsData.Tests.Unit;

/// <summary>
/// Issue #71: the chunking run plans from page ids and hashes, processes pages in bounded
/// batches, and fails loudly. These cover the pure parts: which pages are pending, how page
/// content becomes chunks, and when a run counts as failed.
/// </summary>
[TestClass]
[TestCategory(TestTiers.Unit)]
public class ArticleChunkingRunPlanningTests
{
    [TestMethod]
    public void Classify_NoChunks_IsPendingNotStale()
    {
        var p = ArticleChunkingService.Classify(7, "h1", hasChunks: false, chunksPageContentHash: null);

        Assert.IsNotNull(p);
        Assert.AreEqual(7, p.Value.PageId);
        Assert.IsFalse(p.Value.Stale);
    }

    [TestMethod]
    public void Classify_ChunksStampedWithSameHash_IsUpToDate() => Assert.IsNull(ArticleChunkingService.Classify(7, "h1", hasChunks: true, chunksPageContentHash: "h1"));

    [TestMethod]
    public void Classify_ChunksStampedWithOtherHash_IsStale()
    {
        var p = ArticleChunkingService.Classify(7, "h2", hasChunks: true, chunksPageContentHash: "h1");

        Assert.IsNotNull(p);
        Assert.IsTrue(p.Value.Stale);
    }

    [TestMethod]
    public void Classify_ChunksStampedButPageHasNoHash_IsStale() => Assert.IsTrue(ArticleChunkingService.Classify(7, null, hasChunks: true, chunksPageContentHash: "h1")!.Value.Stale);

    [TestMethod]
    public void Classify_LegacyUnstampedChunks_AreTrusted()
    {
        // Chunks written before pageContentHash existed: the sync deletes chunks on change, so a
        // page that still has them is current. Re-embedding the whole corpus is not wanted.
        Assert.IsNull(ArticleChunkingService.Classify(7, "h1", hasChunks: true, chunksPageContentHash: null));
        Assert.IsNull(ArticleChunkingService.Classify(7, null, hasChunks: true, chunksPageContentHash: null));
    }

    [TestMethod]
    public void BuildChunks_EmptyContent_NoChunks()
    {
        Assert.IsEmpty(ArticleChunkingService.BuildChunks(""));
        Assert.IsEmpty(ArticleChunkingService.BuildChunks("   \n "));
    }

    [TestMethod]
    public void BuildChunks_DropsTinySections_KeepsHeadings()
    {
        var body = new string('x', 200);
        var chunks = ArticleChunkingService.BuildChunks($"{body}\n\n## Biography\n{body}\n\n## Tiny\nshort");

        Assert.HasCount(2, chunks);
        Assert.AreEqual("Introduction", chunks[0].heading);
        Assert.AreEqual("Biography", chunks[1].heading);
    }

    [TestMethod]
    public void BuildChunks_NoChunkExceedsMax()
    {
        // One paragraph far over the cap (no paragraph break to split on) plus a long multi-paragraph section.
        var huge = new string('a', 20_000);
        var paras = string.Join("\n\n", Enumerable.Range(0, 40).Select(i => new string((char)('a' + i % 26), 500)));
        var chunks = ArticleChunkingService.BuildChunks($"## One\n{huge}\n\n## Two\n{paras}");

        Assert.IsGreaterThan(2, chunks.Count);
        Assert.IsTrue(chunks.All(c => c.text.Length <= 6000), "every chunk is capped at MaxChunkChars");
    }

    [TestMethod]
    public void EmbeddingText_PrependsTitleAndHeading()
    {
        Assert.AreEqual("Yoda — Biography: text", ArticleChunkingService.EmbeddingText("Yoda", "Biography", "text"));
        Assert.AreEqual("Yoda: text", ArticleChunkingService.EmbeddingText("Yoda", "", "text"));
    }

    [TestMethod]
    public void Batching_PendingPagesSplitIntoBoundedBatchesInOrder()
    {
        // The run loads content with pending.Chunk(ArticleChunkingPageBatchSize): every page once,
        // in plan order, never more than the batch size in memory.
        var pending = Enumerable.Range(1, 70).Select(i => new ArticleChunkingService.PendingPage(i, false)).ToList();
        var batchSize = new StarWarsData.Models.SettingsOptions().ArticleChunkingPageBatchSize;

        var batches = pending.Chunk(batchSize).ToList();

        Assert.IsTrue(batches.All(b => b.Length <= batchSize));
        CollectionAssert.AreEqual(pending.Select(p => p.PageId).ToList(), batches.SelectMany(b => b).Select(p => p.PageId).ToList());
    }

    [TestMethod]
    public void Summary_Clean_DoesNotFail() => Assert.IsFalse(new ChunkingRunSummary { PendingPages = 100, ProcessedPages = 100 }.ShouldFail);

    [TestMethod]
    public void Summary_Aborted_Fails() => Assert.IsTrue(new ChunkingRunSummary { ProcessedPages = 5, AbortReason = "OpenAI quota" }.ShouldFail);

    [TestMethod]
    public void Summary_FewFailures_Tolerated() => Assert.IsFalse(new ChunkingRunSummary { ProcessedPages = 50, FailedPages = ChunkingRunSummary.MinFailedPagesToFail }.ShouldFail);

    [TestMethod]
    public void Summary_ManyFailures_Fails() => Assert.IsTrue(new ChunkingRunSummary { ProcessedPages = 50, FailedPages = ChunkingRunSummary.MinFailedPagesToFail + 1 }.ShouldFail);

    [TestMethod]
    public void Summary_FailureThresholdScalesWithRunSize()
    {
        // 1% of 20,000 attempted = 200.
        Assert.IsFalse(new ChunkingRunSummary { ProcessedPages = 19_800, FailedPages = 200 }.ShouldFail);
        Assert.IsTrue(new ChunkingRunSummary { ProcessedPages = 19_799, FailedPages = 201 }.ShouldFail);
    }

    [TestMethod]
    public void Summary_ToString_NamesAbortReason() => StringAssert.Contains(new ChunkingRunSummary { AbortReason = "quota" }.ToString(), "aborted: quota");
}
