using Microsoft.AspNetCore.Mvc;
using MongoDB.Bson;
using StarWarsData.Admin.Features.Search;
using StarWarsData.Models;
using StarWarsData.Models.Entities;
using StarWarsData.Models.Queries;
using StarWarsData.Services;

namespace StarWarsData.Admin.Controllers;

[ApiController]
[Route("api/[controller]")]
public class ArticleChunksController(
    ArticleChunkingService chunkingService,
    ChunkEmbeddingConversionService conversionService,
    VectorIndexRecallCheckService recallCheckService,
    ChunkingFreshnessService freshnessService
) : ControllerBase
{
    /// <summary>
    /// Get article chunking progress for the dashboard.
    /// </summary>
    [HttpGet("progress")]
    public async Task<ChunkingProgress> GetProgress(CancellationToken ct)
    {
        return await chunkingService.GetProgressAsync(ct);
    }

    /// <summary>
    /// Dry run of the chunking job: pages it would chunk, chunks and characters it would embed.
    /// Reads only (streams page content in batches); embeds and writes nothing. Takes a minute or
    /// two on a large backlog. Tokens ≈ embeddingChars / 4.
    /// </summary>
    [HttpGet("pending-estimate")]
    public Task<ChunkingEstimate> GetPendingEstimate(CancellationToken ct) => chunkingService.EstimatePendingAsync(ct);

    /// <summary>
    /// Is chunking keeping up? Newest chunk time, pending pages, the last nightly job, and whether
    /// that adds up to stale (<c>Settings.ChunkingStaleWarningDays</c>). Cached for
    /// <c>Settings.ChunkingFreshnessCacheMinutes</c>; <paramref name="refresh"/> recomputes.
    /// </summary>
    [HttpGet("freshness")]
    public Task<ChunkingFreshness> GetFreshness([FromQuery] bool refresh, CancellationToken ct) => freshnessService.GetAsync(refresh, ct);

    /// <summary>
    /// Purge chunks for pages that are no longer eligible (stale/orphaned),
    /// keeping distinct-chunked counts and the dashboard accurate.
    /// </summary>
    [HttpPost("reconcile-orphans")]
    public async Task<IActionResult> ReconcileOrphans(CancellationToken ct)
    {
        var purged = await chunkingService.ReconcileOrphanedChunksAsync(ct);
        return Ok(new { purgedPages = purged });
    }

    // === Vector index + embedding storage (spec 047, issue #61) ===

    /// <summary>Search indexes on <c>search.chunks</c>: status, quantization, and which one the query path uses.</summary>
    [HttpGet("vector-indexes")]
    public Task<List<VectorIndexInfo>> ListVectorIndexes(CancellationToken ct) => chunkingService.ListVectorIndexesAsync(ct);

    /// <summary>
    /// Request a vector index build. Defaults to <c>Settings.ChunksVectorIndexName</c> /
    /// <c>Settings.ChunksVectorIndexQuantization</c>; pass <paramref name="name"/> to build a
    /// replacement next to the live index. Returns at once; mongot builds in the background, so
    /// poll <c>GET vector-indexes</c> until it is READY. A no-op if the name already exists.
    /// </summary>
    [HttpPost("vector-indexes")]
    public async Task<IActionResult> CreateVectorIndex([FromQuery] string? name, [FromQuery] string? quantization, CancellationToken ct)
    {
        if (quantization is not null && !VectorIndexQuantization.IsValid(quantization.Trim().ToLowerInvariant()))
            return BadRequest(new { error = "quantization must be none, scalar or binary" });
        await chunkingService.CreateVectorIndexAsync(name, quantization, ct);
        return Ok(await chunkingService.ListVectorIndexesAsync(ct));
    }

    /// <summary>Drop a chunks search index. Refuses the active one (<c>Settings.ChunksVectorIndexName</c>).</summary>
    [HttpDelete("vector-indexes/{name}")]
    public async Task<IActionResult> DropVectorIndex(string name, CancellationToken ct)
    {
        try
        {
            return await chunkingService.DropVectorIndexAsync(name, ct) ? Ok(await chunkingService.ListVectorIndexesAsync(ct)) : NotFound(new { error = $"No search index named '{name}'" });
        }
        catch (InvalidOperationException ex)
        {
            return Conflict(new { error = ex.Message });
        }
    }

    /// <summary>Cursor and counters of the float32 embedding conversion job (null body if it never ran).</summary>
    [HttpGet("embedding-conversion")]
    public Task<EmbeddingConversionStatus?> GetEmbeddingConversionStatus(CancellationToken ct) => conversionService.GetStatusAsync(ct);

    /// <summary>Last saved recall-gate result (<c>POST api/Admin/mongo/vector-index-recall-check</c>), or 404.</summary>
    [HttpGet("vector-indexes/recall-check")]
    public async Task<IActionResult> GetRecallCheck(CancellationToken ct)
    {
        var doc = await recallCheckService.GetLastResultAsync(ct);
        return doc is null ? NotFound() : Content(doc.ToJson(new MongoDB.Bson.IO.JsonWriterSettings { OutputMode = MongoDB.Bson.IO.JsonOutputMode.RelaxedExtendedJson }), "application/json");
    }
}
