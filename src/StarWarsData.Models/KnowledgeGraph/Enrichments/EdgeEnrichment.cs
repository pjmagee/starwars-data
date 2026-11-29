using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace StarWarsData.Models.Entities;

/// <summary>
/// One agent-produced addition or refinement to a single edge in <see cref="RelationshipEdge"/>.
/// Stored in the <c>kg.edge_enrichments</c> collection — never collides with Phase 1's
/// or Phase 6's writes to <c>kg.edges</c>. Joined into <c>kg.edges.enriched</c> at read time.
///
/// See <c>specs/018-kg-enrichments-architecture/spec.md</c>.
/// </summary>
public sealed class EdgeEnrichment
{
    [BsonId]
    [BsonRepresentation(BsonType.ObjectId)]
    public string Id { get; set; } = ObjectId.GenerateNewId().ToString();

    /// <summary>Source node's PageId — matches <see cref="RelationshipEdge.FromId"/>.</summary>
    [BsonElement("fromId")]
    public int FromId { get; set; }

    /// <summary>Target node's PageId — matches <see cref="RelationshipEdge.ToId"/>.</summary>
    [BsonElement("toId")]
    public int ToId { get; set; }

    /// <summary>Canonical edge label — matches <see cref="RelationshipEdge.Label"/>.</summary>
    [BsonElement("label")]
    public string Label { get; set; } = string.Empty;

    [BsonElement("operation")]
    [BsonRepresentation(BsonType.String)]
    public EnrichmentOperation Operation { get; set; }

    /// <summary>
    /// Enrichment payload. For <see cref="EnrichmentOperation.Add"/> this carries the proposed
    /// edge attributes (weight, fromYear, toYear, meta). For <see cref="EnrichmentOperation.Refine"/>
    /// it carries only the fields being narrowed.
    /// </summary>
    [BsonElement("value")]
    public BsonDocument Value { get; set; } = new();

    [BsonElement("claim")]
    public string Claim { get; set; } = string.Empty;

    [BsonElement("evidence")]
    public List<EnrichmentEvidence> Evidence { get; set; } = [];

    [BsonElement("llmReasoning")]
    [BsonIgnoreIfNull]
    public string? LlmReasoning { get; set; }

    /// <summary>
    /// <c>fromHash|toHash</c>: the <c>raw.pages.contentHash</c> of both endpoint pages when this
    /// enrichment was made. Provenance only: staleness is decided from the evidence, not from
    /// these hashes, so an edit to a busy hub page no longer invalidates every edge touching it
    /// (issue #69). Rows written before that fix carry <c>kg.nodes.contentHash</c> values.
    /// </summary>
    [BsonElement("contentHashAtCreation")]
    public string ContentHashAtCreation { get; set; } = string.Empty;

    [BsonElement("status")]
    [BsonRepresentation(BsonType.String)]
    public EnrichmentStatus Status { get; set; } = EnrichmentStatus.Active;

    /// <summary>
    /// Why the enrichment is <see cref="EnrichmentStatus.Stale"/>: one of the
    /// <c>HolocronStaleReasons</c> values. Null when Active, and on rows marked stale
    /// before issue #69 (their reason is only in the <c>kg.events</c> summary).
    /// </summary>
    [BsonElement("staleReason")]
    [BsonIgnoreIfNull]
    public string? StaleReason { get; set; }

    /// <summary>When <see cref="Status"/> last changed after creation (stale or reactivated). Null if never.</summary>
    [BsonElement("statusChangedAt")]
    [BsonIgnoreIfNull]
    public DateTime? StatusChangedAt { get; set; }

    [BsonElement("supersededBy")]
    [BsonIgnoreIfNull]
    [BsonRepresentation(BsonType.ObjectId)]
    public string? SupersededBy { get; set; }

    [BsonElement("createdAt")]
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    [BsonElement("appliedAt")]
    [BsonIgnoreIfNull]
    public DateTime? AppliedAt { get; set; }

    [BsonElement("agentVersion")]
    public string AgentVersion { get; set; } = string.Empty;

    [BsonElement("modelId")]
    public string ModelId { get; set; } = string.Empty;

    /// <summary>
    /// Set by migration 0019 when <see cref="ModelId"/> was rewritten: the mislabelled value it
    /// replaced (<c>"gpt-5.4"</c>). Null on rows written with correct provenance. See ADR-012.
    /// </summary>
    [BsonElement("modelIdCorrectedFrom")]
    [BsonIgnoreIfNull]
    public string? ModelIdCorrectedFrom { get; set; }

    /// <summary>When migration 0019 rewrote <see cref="ModelId"/>. Null on uncorrected rows.</summary>
    [BsonElement("modelIdCorrectedAt")]
    [BsonIgnoreIfNull]
    public DateTime? ModelIdCorrectedAt { get; set; }

    /// <summary>
    /// The <c>kg.enrichment_jobs._id</c> that produced this edge enrichment. Empty for
    /// rows from the legacy synchronous path so they're exempt from the partial unique
    /// constraint <c>{jobId, fromId, toId, label}</c> created by migration 0014.
    /// Combined with that index, an Apply replay is a no-op via duplicate-key.
    /// </summary>
    [BsonElement("jobId")]
    [BsonIgnoreIfNull]
    public string? JobId { get; set; }
}
