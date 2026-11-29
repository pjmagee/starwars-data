using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace StarWarsData.Models.Entities;

/// <summary>
/// A semantically meaningful chunk of a wiki article, stored with its embedding vector
/// for vector search retrieval. Each chunk corresponds to a markdown section (or sub-section)
/// of the original page content.
/// </summary>
public class ArticleChunk
{
    [BsonId]
    [BsonRepresentation(BsonType.ObjectId)]
    public string Id { get; set; } = null!;

    /// <summary>PageId of the source page (matches Page._id).</summary>
    [BsonElement("pageId")]
    public int PageId { get; set; }

    /// <summary>Page title for display/context.</summary>
    [BsonElement("title")]
    public string Title { get; set; } = string.Empty;

    /// <summary>Markdown section heading this chunk came from (e.g. "Biography", "Early life").</summary>
    [BsonElement("heading")]
    public string Heading { get; set; } = string.Empty;

    /// <summary>Wookieepedia URL for the source page.</summary>
    [BsonElement("wikiUrl")]
    public string WikiUrl { get; set; } = string.Empty;

    /// <summary>URL-friendly section anchor derived from heading (spaces → underscores).</summary>
    [BsonElement("section")]
    public string Section { get; set; } = string.Empty;

    /// <summary>Zero-based index of this chunk within the page.</summary>
    [BsonElement("chunkIndex")]
    public int ChunkIndex { get; set; }

    /// <summary>The chunk text (markdown stripped of boilerplate, with title/heading prefix for embedding).</summary>
    [BsonElement("text")]
    public string Text { get; set; } = string.Empty;

    /// <summary>Infobox type of the source page (e.g. Character, Planet).</summary>
    [BsonElement("type")]
    public string Type { get; set; } = string.Empty;

    [BsonElement("continuity")]
    [BsonRepresentation(BsonType.String)]
    public Continuity Continuity { get; set; } = Continuity.Unknown;

    [BsonElement("realm")]
    [BsonRepresentation(BsonType.String)]
    public Realm Realm { get; set; } = Realm.Unknown;

    /// <summary>
    /// The embedding vector (<c>Settings.EmbeddingModel</c>, <c>Settings.EmbeddingDimensions</c> — text-embedding-3-small / 1536 by default).
    /// Stored as a packed float32 binData vector (spec 047); legacy docs hold an array of doubles,
    /// and <see cref="EmbeddingVectorSerializer"/> reads both.
    /// </summary>
    [BsonElement("embedding")]
    [BsonSerializer(typeof(EmbeddingVectorSerializer))]
    public float[] Embedding { get; set; } = [];

    /// <summary>
    /// Wookieepedia article URLs this chunk links to — markdown prose links and the
    /// <c>&lt;a href&gt;</c> anchors left in tables — extracted from <see cref="Text"/> by
    /// <c>ArticleChunkingService.ExtractWikiLinks</c>. Each URL is in the
    /// <c>kg.nodes.wikiUrl</c> form (title URL-encoded with <c>Uri.EscapeDataString</c>,
    /// no <c>#fragment</c>), deduped, case-sensitive; non-article namespaces (File:,
    /// Category:, …) are left out. Multikey-indexed (<c>links_1</c>, migration 0012;
    /// backfilled in this form by 0025) so the Holocron agent can answer "which chunks
    /// reference page X" — the canonical "what-links-here" signal, stronger than
    /// infobox-edge ancestry or vector similarity.
    /// </summary>
    [BsonElement("links")]
    public List<string> Links { get; set; } = [];

    /// <summary>
    /// SHA256 hex digest of <see cref="Text"/> at chunk-write time. Used by the Holocron
    /// async pipeline (Design-020) to detect chunk-content changes between enrichment
    /// runs — when re-enhancing a node, chunks whose hash matches the per-(node, chunk)
    /// ledger entry are skipped, so unchanged content is never re-processed.
    /// Backfilled across the existing corpus by migration 0013-chunk-content-hash.
    /// </summary>
    [BsonElement("contentHash")]
    public string ContentHash { get; set; } = string.Empty;

    /// <summary>
    /// <c>raw.pages.contentHash</c> of the page when this chunk was written. The chunking job
    /// re-chunks a page whose chunks carry a different hash, so a page whose chunks the sync
    /// failed to delete still gets fresh chunks (issue #71). Null on chunks written before it
    /// existed; those pages count as up to date, because the sync deletes chunks on change.
    /// </summary>
    [BsonElement("pageContentHash")]
    [BsonIgnoreIfNull]
    public string? PageContentHash { get; set; }

    [BsonElement("createdAt")]
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
