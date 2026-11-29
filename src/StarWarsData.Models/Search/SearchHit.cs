namespace StarWarsData.Models.Entities;

/// <summary>
/// Unified search result shape returned by every search strategy (keyword, semantic, hybrid).
/// Consumed by <c>SearchController</c>, <c>MapService</c>, and the GraphRAG agent toolkit.
/// </summary>
public class SearchHit
{
    /// <summary>The matching chunk's <c>_id</c> in <c>search.chunks</c>. Empty for keyword-search hits where chunk identity isn't tracked.</summary>
    public string ChunkId { get; set; } = "";
    public int PageId { get; set; }
    public string Title { get; set; } = "";
    public string Heading { get; set; } = "";
    public string Section { get; set; } = "";
    public string WikiUrl { get; set; } = "";
    public string Type { get; set; } = "";
    public string Continuity { get; set; } = "";
    public string Realm { get; set; } = "";
    public string Text { get; set; } = "";
    public double Score { get; set; }

    /// <summary>Constructs a deep link to the specific section within the wiki page.</summary>
    public string SectionUrl => !string.IsNullOrEmpty(WikiUrl) && !string.IsNullOrEmpty(Section) ? $"{WikiUrl}#{Section}" : WikiUrl;
}

/// <summary>A search index on <c>search.chunks</c>, as listed by the Admin vector-index endpoints (spec 047).</summary>
/// <param name="Active">True for the index the query path uses (<c>Settings.ChunksVectorIndexName</c>).</param>
/// <param name="Quantization">Vector-field quantization (<c>none</c>/<c>scalar</c>/<c>binary</c>), or null for a non-vector index.</param>
/// <param name="Definition">mongot's latest definition, as JSON.</param>
public sealed record VectorIndexInfo(string Name, string Status, bool Queryable, bool Active, string? Quantization, string? Definition);

/// <summary>Progress of the Admin job that converts stored embeddings to float32 binData (spec 047).</summary>
public sealed record EmbeddingConversionStatus(string? LastId, long Scanned, long Converted, bool Completed, DateTime? UpdatedAt);
