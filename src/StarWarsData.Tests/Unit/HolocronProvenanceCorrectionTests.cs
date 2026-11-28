using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using StarWarsData.Models.Entities;

namespace StarWarsData.Tests.Unit;

/// <summary>
/// Migration 0019 (ADR-012 amendment 2026-11-28) adds <c>modelIdCorrectedFrom</c> /
/// <c>modelIdCorrectedAt</c> to rows in <c>kg.enrichments</c>, <c>kg.edge_enrichments</c>
/// and <c>kg.enrichment_jobs</c>. None of those models has <c>[BsonIgnoreExtraElements]</c>,
/// so an undeclared field would make every read of a corrected row throw.
/// </summary>
[TestClass]
[TestCategory(TestTiers.Unit)]
public class HolocronProvenanceCorrectionTests
{
    static readonly DateTime CorrectedAt = new(2026, 11, 28, 18, 45, 33, DateTimeKind.Utc);

    static BsonDocument Corrected(BsonDocument serialized)
    {
        serialized["modelId"] = "gpt-5.4-mini";
        serialized["modelIdCorrectedFrom"] = "gpt-5.4";
        serialized["modelIdCorrectedAt"] = CorrectedAt;
        return serialized;
    }

    [TestMethod]
    public void NodeEnrichment_DeserializesCorrectedRow()
    {
        var doc = Corrected(
            new NodeEnrichment
            {
                PageId = 1,
                FieldPath = "Born",
                ModelId = "gpt-5.4",
            }.ToBsonDocument()
        );
        var e = BsonSerializer.Deserialize<NodeEnrichment>(doc);
        Assert.AreEqual("gpt-5.4-mini", e.ModelId);
        Assert.AreEqual("gpt-5.4", e.ModelIdCorrectedFrom);
        Assert.AreEqual(CorrectedAt, e.ModelIdCorrectedAt);
    }

    [TestMethod]
    public void EdgeEnrichment_DeserializesCorrectedRow()
    {
        var doc = Corrected(
            new EdgeEnrichment
            {
                FromId = 1,
                ToId = 2,
                Label = "apprentice_of",
                ModelId = "gpt-5.4",
            }.ToBsonDocument()
        );
        var e = BsonSerializer.Deserialize<EdgeEnrichment>(doc);
        Assert.AreEqual("gpt-5.4-mini", e.ModelId);
        Assert.AreEqual("gpt-5.4", e.ModelIdCorrectedFrom);
        Assert.AreEqual(CorrectedAt, e.ModelIdCorrectedAt);
    }

    [TestMethod]
    public void HolocronJob_DeserializesCorrectedRow()
    {
        var doc = Corrected(
            new HolocronJob
            {
                PageId = 1,
                NodeName = "Darth Sidious",
                ModelId = "gpt-5.4",
            }.ToBsonDocument()
        );
        var j = BsonSerializer.Deserialize<HolocronJob>(doc);
        Assert.AreEqual("gpt-5.4-mini", j.ModelId);
        Assert.AreEqual("gpt-5.4", j.ModelIdCorrectedFrom);
        Assert.AreEqual(CorrectedAt, j.ModelIdCorrectedAt);
    }

    [TestMethod]
    public void NewRows_DoNotEmitCorrectionMarker()
    {
        var doc = new NodeEnrichment { ModelId = "gpt-5.4-mini" }.ToBsonDocument();
        Assert.IsFalse(doc.Contains("modelIdCorrectedFrom"));
        Assert.IsFalse(doc.Contains("modelIdCorrectedAt"));
    }
}
