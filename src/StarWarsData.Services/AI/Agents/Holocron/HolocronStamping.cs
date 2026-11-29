using MongoDB.Bson;
using MongoDB.Driver;
using StarWarsData.Models;
using StarWarsData.Models.Entities;

namespace StarWarsData.Services.AI.Agents.Holocron;

/// <summary>
/// Provenance stamps written onto new enrichments by both Holocron write paths (the sync
/// <c>HolocronAgent</c> and the async <c>HolocronApplyExecutor</c>), issue #69:
/// <list type="bullet">
///   <item><c>contentHashAtCreation</c> comes from <c>raw.pages.contentHash</c>, the current source.
///         <c>kg.nodes.contentHash</c> lags it whenever the KG hasn't been rebuilt since the last wiki
///         sync, which used to build a mismatch in from creation. It is provenance only now.</item>
///   <item>Each evidence item records its chunk's <c>contentHash</c>, the staleness sweep's cheapest check.</item>
/// </list>
/// </summary>
public static class HolocronStamping
{
    /// <summary>
    /// The hash to stamp for each page: <c>raw.pages.contentHash</c>, falling back to
    /// <c>kg.nodes.contentHash</c> when the raw page has none. Pages with neither are absent.
    /// </summary>
    public static async Task<Dictionary<int, string>> LoadPageHashesAsync(IMongoCollection<BsonDocument> pages, IMongoCollection<GraphNode> nodes, IEnumerable<int> pageIds, CancellationToken ct)
    {
        var ids = pageIds.Where(id => id > 0).Distinct().ToList();
        var result = new Dictionary<int, string>();
        if (ids.Count == 0)
            return result;

        var raw = await pages.Find(Builders<BsonDocument>.Filter.In(MongoFields.Id, ids)).Project(new BsonDocument { { MongoFields.Id, 1 }, { PageBsonFields.ContentHash, 1 } }).ToListAsync(ct);
        foreach (var doc in raw)
        {
            if (doc.TryGetValue(PageBsonFields.ContentHash, out var h) && h.IsString && !string.IsNullOrEmpty(h.AsString))
                result[doc[MongoFields.Id].AsInt32] = h.AsString;
        }

        var missing = ids.Where(id => !result.ContainsKey(id)).ToList();
        if (missing.Count > 0)
        {
            var fromNodes = await nodes.Find(Builders<GraphNode>.Filter.In(n => n.PageId, missing)).Project(n => new { n.PageId, n.ContentHash }).ToListAsync(ct);
            foreach (var n in fromNodes)
            {
                if (!string.IsNullOrEmpty(n.ContentHash))
                    result[n.PageId] = n.ContentHash;
            }
        }
        return result;
    }

    /// <summary>Current <c>contentHash</c> of each cited chunk that exists. Malformed ids are skipped.</summary>
    public static async Task<Dictionary<string, string>> LoadChunkHashesAsync(IMongoCollection<ArticleChunk> chunks, IEnumerable<string?> chunkIds, CancellationToken ct)
    {
        var ids = chunkIds.Where(id => !string.IsNullOrEmpty(id) && ObjectId.TryParse(id, out _)).Distinct().ToList();
        if (ids.Count == 0)
            return new Dictionary<string, string>(StringComparer.Ordinal);
        var found = await chunks.Find(Builders<ArticleChunk>.Filter.In(c => c.Id, ids!)).Project(c => new { c.Id, c.ContentHash }).ToListAsync(ct);
        return found.ToDictionary(c => c.Id, c => c.ContentHash ?? string.Empty, StringComparer.Ordinal);
    }

    /// <summary>Look up a chunk hash for <see cref="HolocronPreflight.BuildEvidence"/>; null when unknown.</summary>
    public static string? ChunkHash(IReadOnlyDictionary<string, string> chunkHashes, string? chunkId) =>
        !string.IsNullOrEmpty(chunkId) && chunkHashes.TryGetValue(chunkId, out var h) && !string.IsNullOrEmpty(h) ? h : null;
}
