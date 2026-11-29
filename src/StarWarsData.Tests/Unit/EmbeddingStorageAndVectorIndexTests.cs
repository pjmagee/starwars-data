using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using StarWarsData.Models;
using StarWarsData.Models.Entities;
using StarWarsData.Services;
using StarWarsData.Tests.Infrastructure;

namespace StarWarsData.Tests.Unit;

/// <summary>
/// Spec 047 / issue #61: float32 binData embedding storage (both shapes readable during the
/// conversion), the quantized vector-index definition, and numCandidates from settings.
/// </summary>
[TestClass]
[TestCategory(TestTiers.Unit)]
public class EmbeddingStorageAndVectorIndexTests
{
    static float[] SampleVector(int dims = 1536)
    {
        var rng = new Random(47);
        return Enumerable.Range(0, dims).Select(_ => (float)(rng.NextDouble() * 2 - 1) * 0.05f).ToArray();
    }

    [TestMethod]
    public void Float32Encoding_IsPackedBinDataVector_AndRoundTripsExactly()
    {
        var v = SampleVector();
        var encoded = EmbeddingVectorBson.Encode(v, EmbeddingStorageFormats.Float32);

        var bin = (BsonBinaryData)encoded;
        Assert.AreEqual(BsonBinarySubType.Vector, bin.SubType);
        Assert.AreEqual((byte)BinaryVectorDataType.Float32, bin.Bytes[0], "dtype byte");
        Assert.AreEqual(2 + 4 * v.Length, bin.Bytes.Length, "2-byte header + 4 bytes per float");
        Assert.IsTrue(EmbeddingVectorBson.IsFloat32Vector(encoded));
        CollectionAssert.AreEqual(v, EmbeddingVectorBson.Decode(encoded));
    }

    [TestMethod]
    public void LegacyDoubleArray_DecodesToTheSameFloats()
    {
        var v = SampleVector();
        var legacy = EmbeddingVectorBson.Encode(v, EmbeddingStorageFormats.Double);
        Assert.IsInstanceOfType<BsonArray>(legacy);
        Assert.IsFalse(EmbeddingVectorBson.IsFloat32Vector(legacy));
        CollectionAssert.AreEqual(v, EmbeddingVectorBson.Decode(legacy));
    }

    [TestMethod]
    public void Decode_NullIsEmpty_AndOtherTypesThrow()
    {
        Assert.AreEqual(0, EmbeddingVectorBson.Decode(BsonNull.Value).Length);
        Assert.AreEqual(0, EmbeddingVectorBson.Decode(null).Length);
        Assert.ThrowsExactly<FormatException>(() => EmbeddingVectorBson.Decode(new BsonString("x")));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => EmbeddingVectorBson.Encode([1f], "half"));
    }

    [TestMethod]
    public void ArticleChunk_DeserializesBothStoredShapes_AndSerializesFloat32()
    {
        var v = SampleVector();
        foreach (var format in new[] { EmbeddingStorageFormats.Double, EmbeddingStorageFormats.Float32 })
        {
            var doc = new BsonDocument
            {
                { "_id", ObjectId.GenerateNewId() },
                { "pageId", 7 },
                { "title", "Tatooine" },
                { "embedding", EmbeddingVectorBson.Encode(v, format) },
            };
            var chunk = BsonSerializer.Deserialize<ArticleChunk>(doc);
            CollectionAssert.AreEqual(v, chunk.Embedding, format);
        }

        var written = new ArticleChunk { Id = ObjectId.GenerateNewId().ToString(), Embedding = v }.ToBsonDocument();
        Assert.IsTrue(EmbeddingVectorBson.IsFloat32Vector(written["embedding"]));
    }

    [TestMethod]
    public void ChunkWriter_HonoursStorageFormat_AndAssignsAnId()
    {
        var v = SampleVector(8);
        var asFloat32 = ArticleChunkingService.ToStorageDocument(new ArticleChunk { Embedding = v }, EmbeddingStorageFormats.Float32);
        var asDouble = ArticleChunkingService.ToStorageDocument(new ArticleChunk { Embedding = v }, EmbeddingStorageFormats.Double);

        Assert.IsTrue(EmbeddingVectorBson.IsFloat32Vector(asFloat32["embedding"]));
        Assert.IsInstanceOfType<BsonArray>(asDouble["embedding"]);
        Assert.IsInstanceOfType<BsonObjectId>(asFloat32["_id"]);
    }

    [TestMethod]
    [DataRow(VectorIndexQuantization.Binary)]
    [DataRow(VectorIndexQuantization.Scalar)]
    public void VectorIndexDefinition_CarriesQuantization(string quantization)
    {
        var def = ArticleChunkingService.BuildVectorIndexDefinition(1536, quantization);
        var fields = def["fields"].AsBsonArray.Select(f => f.AsBsonDocument).ToList();
        var vector = fields.Single(f => f["type"] == "vector");

        Assert.AreEqual(quantization, vector["quantization"].AsString);
        Assert.AreEqual(1536, vector["numDimensions"].AsInt32);
        Assert.AreEqual("cosine", vector["similarity"].AsString);
        CollectionAssert.AreEquivalent(new[] { "type", "continuity", "realm" }, fields.Where(f => f["type"] == "filter").Select(f => f["path"].AsString).ToArray());
    }

    [TestMethod]
    public void VectorIndexDefinition_NoneOmitsQuantization_AndUnknownThrows()
    {
        var vector = ArticleChunkingService.BuildVectorIndexDefinition(1536, VectorIndexQuantization.None)["fields"][0].AsBsonDocument;
        Assert.IsFalse(vector.Contains("quantization"));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => ArticleChunkingService.BuildVectorIndexDefinition(1536, "int4"));
    }

    [TestMethod]
    public void Defaults_FollowTheResearch()
    {
        var s = new SettingsOptions();
        Assert.AreEqual(VectorIndexQuantization.Binary, s.ChunksVectorIndexQuantization);
        Assert.AreEqual(40, s.VectorNumCandidatesMultiplier);
        Assert.AreEqual(EmbeddingStorageFormats.Float32, s.EmbeddingStorageFormat);
        Assert.AreEqual("chunks_vector_index_bq", s.ChunksVectorIndexName);
    }

    [TestMethod]
    [DataRow(10, 40, 400)]
    [DataRow(15, 40, 600)]
    [DataRow(10, 20, 200)]
    [DataRow(500, 40, 10_000)] // mongot caps numCandidates at 10,000
    [DataRow(10, 0, 10)] // never below limit
    public void NumCandidates_IsLimitTimesMultiplier(int limit, int multiplier, int expected) => Assert.AreEqual(expected, SemanticSearchService.NumCandidatesFor(limit, multiplier));

    [TestMethod]
    public void RecallGate_OverlapAndPercentile()
    {
        BsonValue[] truth = [1, 2, 3, 4];
        Assert.AreEqual(0.75, VectorIndexRecallCheckService.Overlap(new BsonValue[] { 1, 2, 4, 9 }, truth));
        Assert.AreEqual(0, VectorIndexRecallCheckService.Overlap(new BsonValue[] { 1 }, []));
        var lat = Enumerable.Range(1, 100).Select(i => (long)i).ToList();
        Assert.AreEqual(95, VectorIndexRecallCheckService.Percentile(lat, 95));
        Assert.AreEqual(50, VectorIndexRecallCheckService.Percentile(lat, 50));
        Assert.AreEqual(0, VectorIndexRecallCheckService.Percentile([], 95));
    }
}
