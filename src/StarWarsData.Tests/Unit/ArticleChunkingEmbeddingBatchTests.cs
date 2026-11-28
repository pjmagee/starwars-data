using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MongoDB.Driver;
using StarWarsData.Models;
using StarWarsData.Services;
using StarWarsData.Tests.Infrastructure;

namespace StarWarsData.Tests.Unit;

/// <summary>
/// Phase 4 embedding batching (issue #42 D quick win): many inputs per /v1/embeddings call,
/// order preserved, per-input truncate-and-retry fallback when a batch hits a token limit.
/// No Mongo traffic — <see cref="MongoClient"/> connects lazily and EmbedBatchedAsync never touches it.
/// </summary>
[TestClass]
[TestCategory(TestTiers.Unit)]
public class ArticleChunkingEmbeddingBatchTests
{
    public TestContext TestContext { get; set; } = null!;

    static ArticleChunkingService CreateService(Microsoft.Extensions.AI.IEmbeddingGenerator<string, Microsoft.Extensions.AI.Embedding<float>> embedder) =>
        new(
            NullLogger<ArticleChunkingService>.Instance,
            Options.Create(new SettingsOptions()),
            new MongoClient("mongodb://localhost:1"),
            embedder,
            new OpenAiStatusService(NullLogger<OpenAiStatusService>.Instance)
        );

    [TestMethod]
    public async Task SmallPage_OneRequest_OrderPreserved()
    {
        var embedder = new FakeEmbeddingGenerator();
        var texts = Enumerable.Range(0, 10).Select(i => $"chunk {i}").ToList();

        var result = await CreateService(embedder).EmbedBatchedAsync(texts, 1, TestContext.CancellationToken);

        Assert.HasCount(1, embedder.Calls);
        CollectionAssert.AreEqual(texts, embedder.Calls[0].ToList());
        Assert.HasCount(10, result);
        // Order: each slot equals what the fake produces for that exact text.
        var reference = new FakeEmbeddingGenerator();
        for (var i = 0; i < texts.Count; i++)
        {
            var expected = (await reference.GenerateAsync([texts[i]], cancellationToken: TestContext.CancellationToken))[0].Vector.ToArray();
            CollectionAssert.AreEqual(expected, result[i]!.Vector.ToArray(), $"slot {i}");
        }
    }

    [TestMethod]
    public async Task ManyInputs_SplitByInputCap()
    {
        var embedder = new FakeEmbeddingGenerator();
        var n = ArticleChunkingService.MaxEmbeddingInputsPerRequest * 2 + 5;
        var texts = Enumerable.Range(0, n).Select(i => $"c{i}").ToList();

        var result = await CreateService(embedder).EmbedBatchedAsync(texts, 1, TestContext.CancellationToken);

        Assert.HasCount(3, embedder.Calls);
        CollectionAssert.AreEqual(texts, embedder.Calls.SelectMany(c => c).ToList(), "inputs sent in order, each once");
        Assert.IsTrue(result.All(r => r is not null));
    }

    [TestMethod]
    public async Task LargeInputs_SplitByCharBudget()
    {
        var embedder = new FakeEmbeddingGenerator();
        // 6000-char chunks (the chunker's max): budget/6000 per request.
        var perRequest = ArticleChunkingService.MaxEmbeddingCharsPerRequest / 6000;
        var texts = Enumerable.Range(0, perRequest + 1).Select(i => new string((char)('a' + i % 26), 6000)).ToList();

        await CreateService(embedder).EmbedBatchedAsync(texts, 1, TestContext.CancellationToken);

        Assert.HasCount(2, embedder.Calls);
        Assert.HasCount(perRequest, embedder.Calls[0]);
        Assert.IsTrue(embedder.Calls.All(c => c.Sum(t => t.Length) <= ArticleChunkingService.MaxEmbeddingCharsPerRequest));
    }

    [TestMethod]
    public async Task TokenLimitInBatch_FallsBackPerInput_OthersStillEmbedded()
    {
        // The marker sits at the END so the 40% truncation removes it on the first retry.
        var bad = new string('x', 100) + "FAIL_THIS";
        var embedder = new FakeEmbeddingGenerator { FailOnSubstring = "FAIL_THIS" };
        var texts = new List<string> { "a", bad, "c" };

        var result = await CreateService(embedder).EmbedBatchedAsync(texts, 1, TestContext.CancellationToken);

        Assert.IsNotNull(result[0]);
        Assert.IsNotNull(result[1], "truncated retry should succeed once the marker is cut off");
        Assert.IsNotNull(result[2]);
        // 1 failed batch + a, bad (fails), bad truncated (ok), c
        Assert.HasCount(5, embedder.Calls);
        Assert.HasCount(3, embedder.Calls[0]);
        Assert.IsTrue(embedder.Calls.Skip(1).All(c => c.Count == 1), "fallback is one input per request");
    }

    [TestMethod]
    public async Task UnembeddableInput_IsNull_OrderOfOthersKept()
    {
        var embedder = new FakeEmbeddingGenerator { FailOnSubstring = "FAIL_THIS" };
        var texts = new List<string> { "FAIL_THIS at the start survives truncation", "ok 1", "ok 2" };

        var result = await CreateService(embedder).EmbedBatchedAsync(texts, 1, TestContext.CancellationToken);

        Assert.IsNull(result[0]);
        var reference = new FakeEmbeddingGenerator();
        CollectionAssert.AreEqual((await reference.GenerateAsync(["ok 2"], cancellationToken: TestContext.CancellationToken))[0].Vector.ToArray(), result[2]!.Vector.ToArray());
    }

    [TestMethod]
    public async Task NonTokenLimitError_Propagates()
    {
        var svc = CreateService(new ThrowingEmbedder());
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => svc.EmbedBatchedAsync(["a", "b"], 1, TestContext.CancellationToken));
    }

    sealed class ThrowingEmbedder : Microsoft.Extensions.AI.IEmbeddingGenerator<string, Microsoft.Extensions.AI.Embedding<float>>
    {
        public Task<Microsoft.Extensions.AI.GeneratedEmbeddings<Microsoft.Extensions.AI.Embedding<float>>> GenerateAsync(
            IEnumerable<string> values,
            Microsoft.Extensions.AI.EmbeddingGenerationOptions? options = null,
            CancellationToken cancellationToken = default
        ) => throw new InvalidOperationException("insufficient_quota");

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }
}
