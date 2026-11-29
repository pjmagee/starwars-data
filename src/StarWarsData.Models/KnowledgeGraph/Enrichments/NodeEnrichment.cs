using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace StarWarsData.Models.Entities;

/// <summary>
/// One agent-produced addition or refinement to a single field on a <see cref="GraphNode"/>.
/// Stored in the <c>kg.enrichments</c> collection — never written by Phase 1.
/// Joined into <c>kg.nodes.enriched</c> at read time for <see cref="EnrichmentStatus.Active"/>
/// enrichments; the staleness sweep decides Active vs Stale from the evidence (issue #69).
///
/// See <c>specs/018-kg-enrichments-architecture/spec.md</c>.
/// </summary>
public sealed class NodeEnrichment
{
    [BsonId]
    [BsonRepresentation(BsonType.ObjectId)]
    public string Id { get; set; } = ObjectId.GenerateNewId().ToString();

    /// <summary>Target node's <c>_id</c> (matches <c>GraphNode.PageId</c>).</summary>
    [BsonElement("pageId")]
    public int PageId { get; set; }

    /// <summary>Dotted path to the field this enrichment targets (e.g. <c>"properties.affiliations"</c>, <c>"temporalFacets"</c>).</summary>
    [BsonElement("fieldPath")]
    public string FieldPath { get; set; } = string.Empty;

    [BsonElement("operation")]
    [BsonRepresentation(BsonType.String)]
    public EnrichmentOperation Operation { get; set; }

    /// <summary>The enrichment payload. Shape depends on <see cref="FieldPath"/> — typically a string, list, or facet doc.</summary>
    [BsonElement("value")]
    public BsonValue Value { get; set; } = BsonNull.Value;

    /// <summary>One-sentence statement of what the agent is asserting about the node.</summary>
    [BsonElement("claim")]
    public string Claim { get; set; } = string.Empty;

    [BsonElement("evidence")]
    public List<EnrichmentEvidence> Evidence { get; set; } = [];

    /// <summary>Free-form summary of the agent's reasoning. Surfaced in the changelog UI.</summary>
    [BsonElement("llmReasoning")]
    [BsonIgnoreIfNull]
    public string? LlmReasoning { get; set; }

    /// <summary>
    /// <c>raw.pages.contentHash</c> of the node's page when this enrichment was made. Provenance
    /// only: staleness is decided from the evidence, not from this hash (issue #69). Rows written
    /// before that fix carry the then-current <c>kg.nodes.contentHash</c> instead.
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

    /// <summary>Set on superseded enrichments — points at the active replacement.</summary>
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
    /// The <c>kg.enrichment_jobs._id</c> that produced this enrichment. Empty for
    /// rows written by the legacy synchronous path (<c>HolocronAgent.EnhanceNodeAsync</c>
    /// / scheduled daily-pass) so they're exempt from the partial unique constraint.
    /// Populated by Design-020's async pipeline on every Apply write — combined with
    /// the partial unique index <c>{jobId, pageId, fieldPath}</c> from migration 0014,
    /// this makes Apply replays idempotent (a partial-Apply crash + resume can't
    /// duplicate enrichments).
    /// </summary>
    [BsonElement("jobId")]
    [BsonIgnoreIfNull]
    public string? JobId { get; set; }
}
