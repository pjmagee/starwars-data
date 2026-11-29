using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using StarWarsData.Models;
using StarWarsData.Models.Entities;
using StarWarsData.Models.Queries;

namespace StarWarsData.Services;

/// <summary>
/// Splits wiki article content into semantically meaningful chunks based on markdown headings,
/// generates embeddings via OpenAI, and stores the chunks for vector search retrieval.
/// </summary>
public partial class ArticleChunkingService
{
    readonly ILogger<ArticleChunkingService> _logger;
    readonly IMongoCollection<BsonDocument> _pages;
    readonly IMongoCollection<ArticleChunk> _chunks;
    readonly IMongoCollection<BsonDocument> _chunksRaw;
    readonly IEmbeddingGenerator<string, Embedding<float>> _embedder;
    readonly OpenAiStatusService _aiStatus;
    readonly int _embeddingDimensions;
    readonly string _vectorIndexName;
    readonly string _vectorIndexQuantization;
    readonly string _embeddingStorageFormat;
    readonly int _pageBatchSize;
    readonly int _concurrency;

    /// <summary>Embedding input tokens reported by OpenAI during the current run.</summary>
    long _embeddingTokens;

    /// <summary>API errors in a row (not quota) after which a run stops.</summary>
    const int MaxConsecutiveApiErrors = 5;

    /// <summary>Target max chars per chunk. Aims for ~1500 tokens of content — a good balance
    /// between semantic richness and staying within model limits. Token-dense content (tables,
    /// URLs) is handled by retry-with-truncation at embedding time.</summary>
    const int MaxChunkChars = 6000;

    /// <summary>Minimum chunk size to avoid tiny low-context fragments.</summary>
    const int MinChunkChars = 100;

    /// <summary>Overlap when sub-splitting large sections by paragraph.</summary>
    const int OverlapChars = 300;

    public ArticleChunkingService(
        ILogger<ArticleChunkingService> logger,
        IOptions<SettingsOptions> settings,
        IMongoClient mongoClient,
        IEmbeddingGenerator<string, Embedding<float>> embedder,
        OpenAiStatusService aiStatus
    )
    {
        _logger = logger;
        var db = mongoClient.GetDatabase(settings.Value.DatabaseName);
        _pages = db.GetCollection<BsonDocument>(Collections.Pages);
        _chunks = db.GetCollection<ArticleChunk>(Collections.SearchChunks);
        _chunksRaw = db.GetCollection<BsonDocument>(Collections.SearchChunks);
        _embedder = embedder;
        _aiStatus = aiStatus;
        _embeddingDimensions = settings.Value.EmbeddingDimensions;
        _vectorIndexName = settings.Value.ChunksVectorIndexName;
        _vectorIndexQuantization = settings.Value.ChunksVectorIndexQuantization;
        _embeddingStorageFormat = settings.Value.EmbeddingStorageFormat;
        _pageBatchSize = Math.Max(1, settings.Value.ArticleChunkingPageBatchSize);
        _concurrency = Math.Max(1, settings.Value.ArticleChunkingConcurrency);
    }

    /// <summary>Max inputs per <c>/v1/embeddings</c> request (OpenAI hard limit is 2048).</summary>
    internal const int MaxEmbeddingInputsPerRequest = 96;

    /// <summary>
    /// Char budget per <c>/v1/embeddings</c> request. OpenAI caps a request at 300k tokens across
    /// all inputs; even at a worst case of ~1 token/char this stays under it.
    /// </summary>
    internal const int MaxEmbeddingCharsPerRequest = 200_000;

    static bool IsTokenLimitError(Exception ex) => ex.Message.Contains("maximum context length") || ex.Message.Contains("maximum input length");

    /// <summary>
    /// Embeds <paramref name="texts"/> with as few requests as possible, preserving order:
    /// result[i] is the embedding for texts[i], or null if it could not be embedded.
    /// Inputs are grouped into requests bounded by <see cref="MaxEmbeddingInputsPerRequest"/> and
    /// <see cref="MaxEmbeddingCharsPerRequest"/>. If a batch request fails with a token-limit error
    /// (one oversized input fails the whole request), that batch falls back to the original
    /// one-input-per-request path with progressive 40% truncation (3 attempts). Any other error
    /// propagates, as before (quota/rate-limit handling lives in the caller).
    /// </summary>
    internal async Task<IReadOnlyList<Embedding<float>?>> EmbedBatchedAsync(IReadOnlyList<string> texts, int pageId, CancellationToken ct)
    {
        var results = new Embedding<float>?[texts.Count];
        var start = 0;
        while (start < texts.Count)
        {
            // Build the next batch [start, end) within the input + char budgets (always ≥1 input).
            var end = start;
            var chars = 0;
            while (end < texts.Count && end - start < MaxEmbeddingInputsPerRequest && (end == start || chars + texts[end].Length <= MaxEmbeddingCharsPerRequest))
            {
                chars += texts[end].Length;
                end++;
            }

            var batch = texts.Skip(start).Take(end - start).ToList();
            var batchOk = false;
            try
            {
                var generated = await _embedder.GenerateAsync(batch, cancellationToken: ct);
                CountTokens(generated);
                if (generated.Count == batch.Count)
                {
                    for (var i = 0; i < batch.Count; i++)
                        results[start + i] = generated[i];
                    batchOk = true;
                    _aiStatus.RecordSuccess("Embeddings");
                }
                else
                {
                    _logger.LogWarning("Embedding batch for page {PageId} returned {Got} vectors for {Sent} inputs — retrying per input", pageId, generated.Count, batch.Count);
                }
            }
            catch (Exception ex) when (IsTokenLimitError(ex))
            {
                _logger.LogWarning("Embedding batch [{Start}..{End}) for page {PageId} exceeded a token limit — retrying per input", start, end, pageId);
            }

            if (!batchOk)
            {
                for (var i = start; i < end; i++)
                    results[i] = await EmbedSingleWithTruncationAsync(texts[i], i, pageId, ct);
            }

            start = end;
        }

        return results;
    }

    void CountTokens(GeneratedEmbeddings<Embedding<float>> generated)
    {
        if (generated.Usage?.InputTokenCount is { } tokens)
            Interlocked.Add(ref _embeddingTokens, tokens);
    }

    /// <summary>The original per-input path: up to 3 attempts, truncating by 40% on each token-limit error.</summary>
    async Task<Embedding<float>?> EmbedSingleWithTruncationAsync(string text, int index, int pageId, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                var result = await _embedder.GenerateAsync([text], cancellationToken: ct);
                CountTokens(result);
                _aiStatus.RecordSuccess("Embeddings");
                return result[0];
            }
            catch (Exception ex) when (IsTokenLimitError(ex))
            {
                text = text[..(int)(text.Length * 0.6)];
                _logger.LogWarning("Chunk {Index} for page {PageId} exceeded token limit, truncating to {Len} chars (attempt {Attempt})", index, pageId, text.Length, attempt + 1);
            }
        }

        _logger.LogWarning("Skipping chunk {Index} for page {PageId} — could not embed after truncation", index, pageId);
        return null;
    }

    /// <summary>A page the run will chunk. <see cref="Stale"/>: it has chunks written for older content.</summary>
    internal readonly record struct PendingPage(int PageId, bool Stale);

    /// <summary>
    /// Whether an eligible page needs chunking. No chunks: yes. Chunks stamped with another
    /// <c>raw.pages.contentHash</c>: yes, they are stale. Chunks without a stamp (written before
    /// <see cref="ArticleChunk.PageContentHash"/> existed): no, because the sync deletes a page's
    /// chunks when its content changes. Returns null when the page is up to date.
    /// </summary>
    internal static PendingPage? Classify(int pageId, string? pageContentHash, bool hasChunks, string? chunksPageContentHash)
    {
        if (!hasChunks)
            return new PendingPage(pageId, Stale: false);
        if (chunksPageContentHash is null)
            return null;
        return string.Equals(chunksPageContentHash, pageContentHash, StringComparison.Ordinal) ? null : new PendingPage(pageId, Stale: true);
    }

    /// <summary>
    /// Every eligible page that needs chunking, in page-id order. Reads only ids and hashes (a few
    /// MB for the whole corpus), never page content; that is what kept the old run from fitting
    /// in 3 GB (issue #71).
    /// </summary>
    internal async Task<List<PendingPage>> FindPendingPagesAsync(CancellationToken ct)
    {
        // One row per chunked page with its page-content stamp. The $sort + $group/$first shape
        // runs as a DISTINCT_SCAN on ix_pageId_pageContentHash (migration 0023), so no chunk
        // document (or embedding) is read.
        var chunked = new Dictionary<int, string?>();
        var pipeline = new[]
        {
            new BsonDocument("$sort", new BsonDocument { { ArticleChunkBsonFields.PageId, 1 }, { ArticleChunkBsonFields.PageContentHash, 1 } }),
            new BsonDocument("$group", new BsonDocument { { MongoFields.Id, "$" + ArticleChunkBsonFields.PageId }, { "h", new BsonDocument("$first", "$" + ArticleChunkBsonFields.PageContentHash) } }),
        };
        using (var cursor = await _chunksRaw.AggregateAsync<BsonDocument>(pipeline, new AggregateOptions { AllowDiskUse = true }, ct))
        {
            while (await cursor.MoveNextAsync(ct))
            {
                foreach (var d in cursor.Current)
                {
                    var h = d.GetValue("h", BsonNull.Value);
                    chunked[d[MongoFields.Id].ToInt32()] = h.IsString ? h.AsString : null;
                }
            }
        }

        var pending = new List<PendingPage>();
        var options = new FindOptions<BsonDocument, BsonDocument>
        {
            Projection = new BsonDocument { { MongoFields.Id, 1 }, { PageBsonFields.ContentHash, 1 } },
            Sort = new BsonDocument(MongoFields.Id, 1),
            BatchSize = 5000,
        };
        using (var cursor = await _pages.FindAsync(BuildEligibleFilter(), options, ct))
        {
            while (await cursor.MoveNextAsync(ct))
            {
                foreach (var d in cursor.Current)
                {
                    var pageId = d[MongoFields.Id].ToInt32();
                    var hash = d.GetValue(PageBsonFields.ContentHash, BsonNull.Value);
                    var hasChunks = chunked.TryGetValue(pageId, out var chunkHash);
                    if (Classify(pageId, hash.IsString ? hash.AsString : null, hasChunks, chunkHash) is { } p)
                        pending.Add(p);
                }
            }
        }

        return pending;
    }

    static readonly BsonDocument PageContentProjection = new()
    {
        { MongoFields.Id, 1 },
        { PageBsonFields.Title, 1 },
        { PageBsonFields.WikiUrl, 1 },
        { PageBsonFields.Content, 1 },
        { PageBsonFields.ContentHash, 1 },
        { PageBsonFields.Continuity, 1 },
        { PageBsonFields.Realm, 1 },
        { PageBsonFields.InfoboxTemplate, 1 },
    };

    /// <summary>
    /// Loads one batch of pages with their content. The eligibility filter is applied again
    /// because a page can change between planning and loading.
    /// </summary>
    Task<List<BsonDocument>> LoadPagesAsync(IEnumerable<int> pageIds, CancellationToken ct) =>
        _pages
            .Find(Builders<BsonDocument>.Filter.And(Builders<BsonDocument>.Filter.In(MongoFields.Id, pageIds), new BsonDocumentFilterDefinition<BsonDocument>(BuildEligibleFilter())))
            .Project(PageContentProjection)
            .ToListAsync(ct);

    /// <summary>
    /// Splits page content into (heading, text) chunks: by markdown heading, boilerplate stripped,
    /// sections under <see cref="MinChunkChars"/> dropped, long sections split by paragraph with
    /// overlap, and every chunk capped at <see cref="MaxChunkChars"/>.
    /// </summary>
    internal static List<(string heading, string text)> BuildChunks(string content)
    {
        var chunks = new List<(string heading, string text)>();
        if (string.IsNullOrWhiteSpace(content))
            return chunks;

        foreach (var (heading, text) in SplitByMarkdownHeadings(content))
        {
            var cleaned = StripBoilerplate(text);
            if (string.IsNullOrWhiteSpace(cleaned) || cleaned.Length < MinChunkChars)
                continue;

            if (cleaned.Length <= MaxChunkChars)
                chunks.Add((heading, cleaned));
            else
                foreach (var subChunk in SplitByParagraph(cleaned))
                    chunks.Add((heading, subChunk.Length > MaxChunkChars ? subChunk[..MaxChunkChars] : subChunk));
        }

        return chunks;
    }

    /// <summary>The text sent to the embedding model: title and heading prepended for context.</summary>
    internal static string EmbeddingText(string title, string heading, string text) => string.IsNullOrWhiteSpace(heading) ? $"{title}: {text}" : $"{title} — {heading}: {text}";

    static string? OptionalString(BsonDocument doc, string field) => doc.TryGetValue(field, out var v) && v.IsString ? v.AsString : null;

    static TEnum ParseEnum<TEnum>(BsonDocument doc, string field, TEnum fallback)
        where TEnum : struct, Enum => OptionalString(doc, field) is { } s && Enum.TryParse<TEnum>(s, true, out var e) ? e : fallback;

    /// <summary>Result of chunking one page.</summary>
    internal readonly record struct PageChunkResult(int ChunksWritten, int ChunksNotEmbedded);

    /// <summary>
    /// Chunks, embeds and stores one page. The page's existing chunks are replaced (delete, then
    /// insert), so re-processing a page never duplicates chunks. <paramref name="writeCt"/> is the
    /// run's own token: an abort raised by another page stops embedding but not a write in flight.
    /// </summary>
    async Task<PageChunkResult> ProcessPageAsync(BsonDocument doc, CancellationToken ct, CancellationToken writeCt)
    {
        var pageId = doc[MongoFields.Id].ToInt32();
        var title = OptionalString(doc, PageBsonFields.Title) ?? $"Page {pageId}";
        var chunks = BuildChunks(OptionalString(doc, PageBsonFields.Content) ?? "");
        if (chunks.Count == 0)
            return new PageChunkResult(0, 0);

        var embedded = await EmbedBatchedAsync(chunks.Select(ch => EmbeddingText(title, ch.heading, ch.text)).ToList(), pageId, ct);

        var template = doc.TryGetValue(PageBsonFields.Infobox, out var ib) && ib.IsBsonDocument ? OptionalString(ib.AsBsonDocument, InfoboxBsonFields.Template) : null;
        var type = template is null ? KgNodeTypes.Unknown : RecordService.SanitizeTemplateName(template);
        var continuity = ParseEnum(doc, PageBsonFields.Continuity, Continuity.Unknown);
        var realm = ParseEnum(doc, PageBsonFields.Realm, Realm.Unknown);
        var wikiUrl = OptionalString(doc, PageBsonFields.WikiUrl) ?? "";
        var pageContentHash = OptionalString(doc, PageBsonFields.ContentHash);

        var chunkDocs = new List<BsonDocument>(chunks.Count);
        for (var i = 0; i < chunks.Count; i++)
        {
            var vec = embedded[i]?.Vector.ToArray();
            if (vec is null || vec.All(v => v == 0f))
                continue; // failed to embed

            chunkDocs.Add(
                ToStorageDocument(
                    new ArticleChunk
                    {
                        PageId = pageId,
                        Title = title,
                        WikiUrl = wikiUrl,
                        Heading = chunks[i].heading,
                        Section = chunks[i].heading.Replace(' ', '_'),
                        ChunkIndex = i,
                        Text = chunks[i].text,
                        Type = type,
                        Continuity = continuity,
                        Realm = realm,
                        Embedding = vec,
                        Links = ExtractWikiLinks(chunks[i].text),
                        ContentHash = ComputeContentHash(chunks[i].text),
                        PageContentHash = pageContentHash,
                    }
                )
            );
        }

        await _chunksRaw.DeleteManyAsync(new BsonDocument(ArticleChunkBsonFields.PageId, pageId), writeCt);
        if (chunkDocs.Count > 0)
            await _chunksRaw.InsertManyAsync(chunkDocs, cancellationToken: writeCt);
        return new PageChunkResult(chunkDocs.Count, chunks.Count - chunkDocs.Count);
    }

    /// <summary>
    /// Chunks and embeds every eligible page that has no chunks, or whose chunks are stale.
    /// The run plans from page ids and hashes, then loads <c>Settings.ArticleChunkingPageBatchSize</c>
    /// pages of content at a time and embeds <c>Settings.ArticleChunkingConcurrency</c> of them in
    /// parallel, so memory stays bounded by one batch whatever the backlog (issue #71). It is
    /// resumable: a page is done once its chunks are written, and a re-run skips it.
    /// A quota/rate-limit error, or 5 API errors in a row, stops the run; the job then throws
    /// (see <see cref="ChunkingRunSummary.ShouldFail"/>) so Hangfire shows it as failed.
    /// </summary>
    public async Task<ChunkingRunSummary> ProcessAllAsync(CancellationToken ct = default)
    {
        var started = DateTime.UtcNow;
        Interlocked.Exchange(ref _embeddingTokens, 0);

        var pending = await FindPendingPagesAsync(ct);
        var stale = pending.Count(p => p.Stale);
        _logger.LogInformation(
            "Article chunking: {Count} pages to process ({Missing} without chunks, {Stale} with stale chunks); batches of {BatchSize}, concurrency {Concurrency}",
            pending.Count,
            pending.Count - stale,
            stale,
            _pageBatchSize,
            _concurrency
        );

        int processed = 0,
            failed = 0,
            chunksWritten = 0,
            chunksNotEmbedded = 0,
            consecutiveApiErrors = 0,
            batchNo = 0;
        string? abortReason = null;
        using var abort = CancellationTokenSource.CreateLinkedTokenSource(ct);

        void Abort(string reason)
        {
            Interlocked.CompareExchange(ref abortReason, reason, null);
            abort.Cancel();
        }

        foreach (var batch in pending.Chunk(_pageBatchSize))
        {
            if (abort.IsCancellationRequested)
                break;

            var docs = await LoadPagesAsync(batch.Select(p => p.PageId), ct);
            try
            {
                await Parallel.ForEachAsync(docs, new ParallelOptions { MaxDegreeOfParallelism = _concurrency, CancellationToken = abort.Token }, async (doc, token) =>
                {
                    var pageId = doc[MongoFields.Id].ToInt32();
                    try
                    {
                        var result = await ProcessPageAsync(doc, token, ct);
                        Interlocked.Add(ref chunksWritten, result.ChunksWritten);
                        Interlocked.Add(ref chunksNotEmbedded, result.ChunksNotEmbedded);
                        Interlocked.Increment(ref processed);
                        Interlocked.Exchange(ref consecutiveApiErrors, 0);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex) when (IsQuotaOrRateLimit(ex))
                    {
                        _aiStatus.RecordError("Embeddings", ex);
                        _logger.LogWarning(ex, "API quota/rate limit hit on page {PageId}; stopping the run", pageId);
                        Interlocked.Increment(ref failed);
                        Abort($"OpenAI quota/rate limit on page {pageId}: {ex.Message}");
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Failed to chunk page {PageId}", pageId);
                        Interlocked.Increment(ref failed);
                        if (!IsApiError(ex))
                            Interlocked.Exchange(ref consecutiveApiErrors, 0);
                        else if (Interlocked.Increment(ref consecutiveApiErrors) >= MaxConsecutiveApiErrors)
                            Abort($"{MaxConsecutiveApiErrors} consecutive OpenAI API errors; last on page {pageId}: {ex.Message}");
                    }
                });
            }
            catch (OperationCanceledException) when (abort.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                // Aborted by a page above; the summary below reports why.
            }

            if (++batchNo % 10 == 0)
                _logger.LogInformation(
                    "Article chunking progress: {Done}/{Total} pages, {Chunks} chunks, {Failed} failed, {Tokens} embedding tokens",
                    processed + failed,
                    pending.Count,
                    chunksWritten,
                    failed,
                    Interlocked.Read(ref _embeddingTokens)
                );
        }

        ct.ThrowIfCancellationRequested();

        var summary = new ChunkingRunSummary
        {
            PendingPages = pending.Count,
            StalePages = stale,
            ProcessedPages = processed,
            FailedPages = failed,
            ChunksWritten = chunksWritten,
            ChunksNotEmbedded = chunksNotEmbedded,
            EmbeddingTokens = Interlocked.Read(ref _embeddingTokens),
            AbortReason = abortReason,
            StartedAt = started,
            Elapsed = DateTime.UtcNow - started,
        };

        if (summary.ShouldFail)
        {
            _logger.LogError("Article chunking FAILED: {Summary}", summary);
            throw new InvalidOperationException($"Article chunking failed: {summary}");
        }

        _logger.LogInformation("Article chunking complete: {Summary}", summary);
        return summary;
    }

    /// <summary>
    /// Dry run of <see cref="ProcessAllAsync"/>: plans the run and splits every pending page into
    /// chunks, without embedding or writing anything. Streams page content in batches, so it is
    /// safe on prod. Use it to size a backfill (chars / ~4 ≈ tokens).
    /// </summary>
    public async Task<ChunkingEstimate> EstimatePendingAsync(CancellationToken ct = default)
    {
        var pending = await FindPendingPagesAsync(ct);
        long chunks = 0,
            chars = 0;
        foreach (var batch in pending.Chunk(Math.Max(_pageBatchSize, 100)))
        {
            foreach (var doc in await LoadPagesAsync(batch.Select(p => p.PageId), ct))
            {
                var title = OptionalString(doc, PageBsonFields.Title) ?? "";
                foreach (var (heading, text) in BuildChunks(OptionalString(doc, PageBsonFields.Content) ?? ""))
                {
                    chunks++;
                    chars += EmbeddingText(title, heading, text).Length;
                }
            }
        }

        return new ChunkingEstimate
        {
            PendingPages = pending.Count,
            StalePages = pending.Count(p => p.Stale),
            Chunks = chunks,
            EmbeddingChars = chars,
        };
    }

    /// <summary>
    /// Inputs to the chunking staleness check (issue #71): the newest chunk's <c>createdAt</c>
    /// and the pending page counts. The newest-chunk read is a one-key covered scan of
    /// <c>ix_createdAt</c> (migration 0024); the pending count is the same id-and-hash plan
    /// <see cref="ProcessAllAsync"/> and <see cref="EstimatePendingAsync"/> use, without reading
    /// page content.
    /// </summary>
    public async Task<(DateTime? NewestChunkAt, int PendingPages, int StalePages)> GetFreshnessInputsAsync(CancellationToken ct = default)
    {
        var newest = await _chunksRaw
            .Find(FilterDefinition<BsonDocument>.Empty)
            .Sort(Builders<BsonDocument>.Sort.Descending(ArticleChunkBsonFields.CreatedAt))
            .Project(new BsonDocument { { MongoFields.Id, 0 }, { ArticleChunkBsonFields.CreatedAt, 1 } })
            .Limit(1)
            .FirstOrDefaultAsync(ct);
        DateTime? newestAt = newest?.GetValue(ArticleChunkBsonFields.CreatedAt, BsonNull.Value) is { IsValidDateTime: true } v ? v.ToUniversalTime() : null;

        var pending = await FindPendingPagesAsync(ct);
        return (newestAt, pending.Count, pending.Count(p => p.Stale));
    }

    /// <summary>
    /// Get progress stats for the chunking dashboard.
    /// </summary>
    public async Task<ChunkingProgress> GetProgressAsync(CancellationToken ct = default)
    {
        // Total eligible pages (content + infobox + known template).
        var eligibleFilter = BuildEligibleFilter();
        var totalEligible = (int)await _pages.CountDocumentsAsync(eligibleFilter, cancellationToken: ct);

        // Total chunks
        var totalChunks = await _chunks.CountDocumentsAsync(FilterDefinition<ArticleChunk>.Empty, cancellationToken: ct);

        // Distinct chunked pages
        var chunkedPageIds = await _chunks.Distinct(c => c.PageId, FilterDefinition<ArticleChunk>.Empty, cancellationToken: ct).ToListAsync(ct);
        var chunkedPages = chunkedPageIds.Count;

        // Breakdown by type
        var typePipeline = new[]
        {
            new BsonDocument(
                "$group",
                new BsonDocument
                {
                    {
                        MongoFields.Id,
                        new BsonDocument { { ArticleChunkBsonFields.Type, "$" + ArticleChunkBsonFields.Type }, { ArticleChunkBsonFields.PageId, "$" + ArticleChunkBsonFields.PageId } }
                    },
                    { "chunks", new BsonDocument("$sum", 1) },
                }
            ),
            new BsonDocument(
                "$group",
                new BsonDocument
                {
                    { MongoFields.Id, "$_id." + ArticleChunkBsonFields.Type },
                    { "pages", new BsonDocument("$sum", 1) },
                    { "chunks", new BsonDocument("$sum", "$chunks") },
                }
            ),
            new BsonDocument("$sort", new BsonDocument("pages", -1)),
        };

        var chunksRaw = _chunks.Database.GetCollection<BsonDocument>(Collections.SearchChunks);
        var typeResults = await chunksRaw.Aggregate<BsonDocument>(typePipeline, cancellationToken: ct).ToListAsync(ct);

        var byType = typeResults
            .Select(d =>
            {
                var pages = d["pages"].AsInt32;
                var chunks = d["chunks"].ToInt64();
                return new ChunkingTypeProgress
                {
                    Type = d[MongoFields.Id].AsString,
                    Pages = pages,
                    Chunks = chunks,
                    AvgChunksPerPage = pages > 0 ? Math.Round((double)chunks / pages, 1) : 0,
                };
            })
            .ToList();

        // Pending / orphans are SET operations, not arithmetic. chunkedPageIds
        // can contain pages that are no longer eligible (content/infobox cleared)
        // or were removed from raw.pages entirely — counting those against
        // totalEligible is what drove PendingPages negative.
        var eligibleIdSet = await GetEligiblePageIdsAsync(ct);

        var chunkedEligible = chunkedPageIds.Count(id => eligibleIdSet.Contains(id));
        var orphanedChunkPages = chunkedPages - chunkedEligible;
        var pendingPages = totalEligible - chunkedEligible; // >= 0 by construction

        // Throughput: count distinct pages chunked in the last hour
        var oneHourAgo = DateTime.UtcNow.AddHours(-1);
        var recentChunkedPages = await _chunks.Distinct(c => c.PageId, Builders<ArticleChunk>.Filter.Gte(c => c.CreatedAt, oneHourAgo), cancellationToken: ct).ToListAsync(ct);
        var pagesPerHour = (double)recentChunkedPages.Count;
        double? estimatedHoursRemaining = pagesPerHour > 0 ? Math.Round(pendingPages / pagesPerHour, 1) : null;

        return new ChunkingProgress
        {
            TotalEligiblePages = totalEligible,
            ChunkedPages = chunkedEligible,
            PendingPages = pendingPages,
            OrphanedChunkPages = orphanedChunkPages,
            TotalChunks = totalChunks,
            AvgChunksPerPage = chunkedPages > 0 ? Math.Round((double)totalChunks / chunkedPages, 1) : 0,
            PagesPerHour = pagesPerHour,
            EstimatedHoursRemaining = estimatedHoursRemaining,
            ByType = byType,
        };
    }

    /// <summary>
    /// The authoritative "should be chunked" predicate: non-empty content,
    /// an infobox, and a known template type. Single source of truth shared
    /// by progress reporting and orphan reconciliation so the two can't drift.
    /// </summary>
    static BsonDocument BuildEligibleFilter() =>
        new()
        {
            { PageBsonFields.Content, new BsonDocument("$nin", new BsonArray { BsonNull.Value, "" }) },
            { PageBsonFields.Infobox, new BsonDocument("$ne", BsonNull.Value) },
            { PageBsonFields.InfoboxTemplate, new BsonDocument("$ne", BsonNull.Value) },
        };

    /// <summary>
    /// Eligible page IDs as a set. Uses the typed <see cref="Page"/> collection so
    /// the driver maps <c>PageId</c> to the <c>_id</c> element correctly (PageId is
    /// <c>[BsonId]</c>, so a raw BsonDocument include/exclude projection drops it).
    /// </summary>
    async Task<HashSet<int>> GetEligiblePageIdsAsync(CancellationToken ct)
    {
        var typedPages = _pages.Database.GetCollection<Page>(Collections.Pages);
        var ids = await typedPages.Find(new BsonDocumentFilterDefinition<Page>(BuildEligibleFilter())).Project(p => p.PageId).ToListAsync(ct);
        return ids.ToHashSet();
    }

    /// <summary>
    /// Deletes chunks whose page no longer satisfies <see cref="BuildEligibleFilter"/>
    /// (content/infobox cleared, or page removed from raw.pages). Fixes the data
    /// at source so distinct-chunked counts stay accurate and PendingPages can't
    /// be skewed by stale chunks. Returns the number of orphaned pages purged.
    /// </summary>
    public async Task<int> ReconcileOrphanedChunksAsync(CancellationToken ct = default)
    {
        var eligibleIdSet = await GetEligiblePageIdsAsync(ct);

        var chunkedPageIds = await _chunks.Distinct(c => c.PageId, FilterDefinition<ArticleChunk>.Empty, cancellationToken: ct).ToListAsync(ct);
        var orphanIds = chunkedPageIds.Where(id => !eligibleIdSet.Contains(id)).ToList();
        if (orphanIds.Count == 0)
            return 0;

        await _chunks.DeleteManyAsync(Builders<ArticleChunk>.Filter.In(c => c.PageId, orphanIds), ct);
        return orphanIds.Count;
    }

    /// <summary>
    /// Split markdown content by heading boundaries (##, ###, ####).
    /// Returns (heading, sectionText) tuples.
    /// </summary>
    internal static List<(string heading, string text)> SplitByMarkdownHeadings(string content)
    {
        var sections = new List<(string heading, string text)>();

        // Split on markdown headings (## , ### , #### )
        var parts = HeadingSplitRegex().Split(content);

        // First part is content before any heading (intro)
        if (parts.Length > 0 && !string.IsNullOrWhiteSpace(parts[0]))
            sections.Add(("Introduction", parts[0].Trim()));

        // Remaining parts alternate: heading, content, heading, content...
        // The regex captures the heading text as a group
        var matches = HeadingMatchRegex().Matches(content);
        var headingPositions = new List<(int index, string heading)>();

        foreach (Match m in matches)
            headingPositions.Add((m.Index, m.Groups[1].Value.Trim()));

        for (int i = 0; i < headingPositions.Count; i++)
        {
            var heading = headingPositions[i].heading;
            var start = headingPositions[i].index;

            // Find the content between this heading and the next (or end)
            var headingLine = content.IndexOf('\n', start);
            if (headingLine == -1)
                headingLine = start;
            else
                headingLine++;

            var end = i + 1 < headingPositions.Count ? headingPositions[i + 1].index : content.Length;

            var sectionText = content[headingLine..end].Trim();
            if (!string.IsNullOrWhiteSpace(sectionText))
                sections.Add((heading, sectionText));
        }

        // If no headings found, return entire content as single section
        if (sections.Count == 0 && !string.IsNullOrWhiteSpace(content))
            sections.Add(("", content.Trim()));

        return sections;
    }

    /// <summary>
    /// Sub-split a large section by paragraph boundaries with overlap.
    /// </summary>
    internal static List<string> SplitByParagraph(string text)
    {
        var chunks = new List<string>();
        // Split on double newlines (paragraph boundaries)
        var paragraphs = text.Split(["\r\n\r\n", "\n\n"], StringSplitOptions.RemoveEmptyEntries);

        var current = "";
        foreach (var para in paragraphs)
        {
            var trimmed = para.Trim();
            if (string.IsNullOrWhiteSpace(trimmed))
                continue;

            if (current.Length + trimmed.Length + 2 > MaxChunkChars && current.Length > MinChunkChars)
            {
                chunks.Add(current.Trim());
                // Keep overlap from end of previous chunk
                current = current.Length > OverlapChars ? current[^OverlapChars..] + "\n\n" + trimmed : trimmed;
            }
            else
            {
                current = string.IsNullOrEmpty(current) ? trimmed : current + "\n\n" + trimmed;
            }
        }

        if (current.Length >= MinChunkChars)
            chunks.Add(current.Trim());

        return chunks;
    }

    /// <summary>
    /// Strip wiki boilerplate: base64 images, badge links, table markup at the start of content.
    /// </summary>
    internal static string StripBoilerplate(string text)
    {
        // Remove markdown image links with base64 data URIs
        text = Base64ImageRegex().Replace(text, "");
        // Remove standalone base64 image references
        text = DataUriRegex().Replace(text, "");
        // Collapse excessive whitespace
        text = ExcessiveWhitespaceRegex().Replace(text, "\n\n");
        return text.Trim();
    }

    /// <summary>
    /// Ensure indexes exist on the chunks collection.
    /// </summary>
    public async Task EnsureIndexesAsync(CancellationToken ct = default)
    {
        await _chunks.Indexes.CreateManyAsync(
            [
                new CreateIndexModel<ArticleChunk>(Builders<ArticleChunk>.IndexKeys.Ascending(c => c.PageId), new CreateIndexOptions { Name = "ix_pageId" }),
                // Lets the chunking run read every page's chunk stamp as a DISTINCT_SCAN (issue #71, migration 0023).
                new CreateIndexModel<ArticleChunk>(
                    Builders<ArticleChunk>.IndexKeys.Ascending(c => c.PageId).Ascending(c => c.PageContentHash),
                    new CreateIndexOptions { Name = "ix_pageId_pageContentHash" }
                ),
                new CreateIndexModel<ArticleChunk>(Builders<ArticleChunk>.IndexKeys.Ascending(c => c.Type).Ascending(c => c.Continuity), new CreateIndexOptions { Name = "ix_type_continuity" }),
                // createdAt (desc) — Design-037 site-activity "recently chunked" feed and the
                // /activity/chunks browse sort newest-chunked-first; index-backed Find().Sort().Limit
                // replaces the full-collection $group that had no index to stand on.
                new CreateIndexModel<ArticleChunk>(Builders<ArticleChunk>.IndexKeys.Descending(c => c.CreatedAt), new CreateIndexOptions { Name = "ix_createdAt" }),
            ],
            ct
        );

        _logger.LogInformation("Article chunk indexes ensured");
    }

    /// <summary>
    /// Serialize a chunk for insert with its embedding in <c>Settings.EmbeddingStorageFormat</c>
    /// (float32 binData by default, spec 047). The chunk gets its ObjectId here because the
    /// insert goes through the untyped collection.
    /// </summary>
    internal BsonDocument ToStorageDocument(ArticleChunk chunk) => ToStorageDocument(chunk, _embeddingStorageFormat);

    internal static BsonDocument ToStorageDocument(ArticleChunk chunk, string storageFormat)
    {
        if (string.IsNullOrEmpty(chunk.Id))
            chunk.Id = ObjectId.GenerateNewId().ToString();
        var doc = chunk.ToBsonDocument();
        doc[ArticleChunkBsonFields.Embedding] = EmbeddingVectorBson.Encode(chunk.Embedding, storageFormat);
        return doc;
    }

    /// <summary>
    /// The <c>vectorSearch</c> index definition for <c>search.chunks</c>: the embedding field
    /// (cosine, <paramref name="dimensions"/>, optional <paramref name="quantization"/>) plus the
    /// type / continuity / realm filter fields.
    /// </summary>
    public static BsonDocument BuildVectorIndexDefinition(int dimensions, string quantization)
    {
        if (!VectorIndexQuantization.IsValid(quantization))
            throw new ArgumentOutOfRangeException(nameof(quantization), quantization, "Expected none, scalar or binary.");

        var vectorField = new BsonDocument
        {
            { "type", "vector" },
            { "path", ArticleChunkBsonFields.Embedding },
            { "numDimensions", dimensions },
            { "similarity", "cosine" },
        };
        if (quantization != VectorIndexQuantization.None)
            vectorField["quantization"] = quantization;

        return new BsonDocument
        {
            {
                "fields",
                new BsonArray
                {
                    vectorField,
                    new BsonDocument { { "type", "filter" }, { "path", ArticleChunkBsonFields.Type } },
                    new BsonDocument { { "type", "filter" }, { "path", ArticleChunkBsonFields.Continuity } },
                    new BsonDocument { { "type", "filter" }, { "path", ArticleChunkBsonFields.Realm } },
                }
            },
        };
    }

    /// <summary>
    /// Create the chunks vector search index. Defaults: name <c>Settings.ChunksVectorIndexName</c>,
    /// quantization <c>Settings.ChunksVectorIndexQuantization</c>. Pass another
    /// <paramref name="indexName"/> to build a replacement next to the live index (spec 047
    /// zero-downtime switch). Idempotent: an index that already exists under the name is left
    /// alone (its definition is logged when it differs). The build itself is asynchronous in
    /// mongot; poll <see cref="ListVectorIndexesAsync"/> until it is READY.
    /// </summary>
    public async Task CreateVectorIndexAsync(string? indexName, string? quantization, CancellationToken ct = default)
    {
        var name = string.IsNullOrWhiteSpace(indexName) ? _vectorIndexName : indexName.Trim();
        var q = string.IsNullOrWhiteSpace(quantization) ? _vectorIndexQuantization : quantization.Trim().ToLowerInvariant();
        var vectorDef = BuildVectorIndexDefinition(_embeddingDimensions, q);

        var existing = (await ListVectorIndexesAsync(ct)).FirstOrDefault(i => i.Name == name);
        if (existing is not null)
        {
            if (existing.Quantization != q)
                _logger.LogWarning(
                    "Vector index {Index} already exists with quantization={Existing}, not {Requested}; not changing it. Build a new index under another name to switch.",
                    name,
                    existing.Quantization,
                    q
                );
            else
                _logger.LogInformation("Vector index {Index} already exists ({Status}); nothing to do", name, existing.Status);
            return;
        }

        var model = new CreateSearchIndexModel(name: name, type: SearchIndexType.VectorSearch, definition: vectorDef);
        await _chunks.SearchIndexes.CreateOneAsync(model, ct);
        _logger.LogInformation("Vector search index {Index} (quantization={Quantization}) requested on the chunks collection", name, q);
    }

    /// <summary>Hangfire-friendly overload: builds the index named by the settings.</summary>
    public Task CreateVectorIndexAsync(CancellationToken ct = default) => CreateVectorIndexAsync(null, null, ct);

    /// <summary>Search indexes on <c>search.chunks</c>, with which one the query path uses.</summary>
    public async Task<List<VectorIndexInfo>> ListVectorIndexesAsync(CancellationToken ct = default)
    {
        var cursor = await _chunks.SearchIndexes.ListAsync(cancellationToken: ct);
        var docs = await cursor.ToListAsync(ct);
        return docs.Select(d =>
            {
                var name = d.GetValue("name", "").AsString;
                var def = d.GetValue("latestDefinition", BsonNull.Value) as BsonDocument;
                var vectorField = (def?.GetValue("fields", new BsonArray()) as BsonArray)?.OfType<BsonDocument>().FirstOrDefault(f => f.GetValue("type", "").AsString == "vector");
                return new VectorIndexInfo(
                    Name: name,
                    Status: d.GetValue("status", "").AsString,
                    Queryable: d.GetValue("queryable", false).ToBoolean(),
                    Active: name == _vectorIndexName,
                    Quantization: vectorField is null ? null : vectorField.GetValue("quantization", VectorIndexQuantization.None).AsString,
                    Definition: def?.ToJson()
                );
            })
            .ToList();
    }

    /// <summary>
    /// Drop a chunks search index by name. Refuses the index the query path is configured to use
    /// (<c>Settings.ChunksVectorIndexName</c>) so a typo cannot take semantic search offline.
    /// Returns false when no index has that name.
    /// </summary>
    public async Task<bool> DropVectorIndexAsync(string indexName, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(indexName))
            throw new ArgumentException("Index name is required.", nameof(indexName));
        if (indexName == _vectorIndexName)
            throw new InvalidOperationException($"'{indexName}' is the active vector index (Settings.ChunksVectorIndexName); flip the setting before dropping it.");
        if ((await ListVectorIndexesAsync(ct)).All(i => i.Name != indexName))
            return false;
        await _chunks.SearchIndexes.DropOneAsync(indexName, ct);
        _logger.LogInformation("Vector search index {Index} dropped", indexName);
        return true;
    }

    /// <summary>
    /// Stable SHA256 hex digest of a chunk's text. Stored on <see cref="ArticleChunk.ContentHash"/>
    /// at write time and consulted by the Holocron async pipeline (Design-020) to skip
    /// re-processing of unchanged chunks across enhancement runs. Empty input hashes to a
    /// stable empty-string-of-utf8 digest — that's fine; the chunker shouldn't be writing
    /// empty chunks in the first place but the function must be total.
    /// </summary>
    public static string ComputeContentHash(string text)
    {
        var bytes = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text ?? string.Empty));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    /// <summary>
    /// Pulls every Wookieepedia article link out of a chunk's text and dedupes the result.
    /// Stored on <see cref="ArticleChunk.Links"/> with a multikey index so the Holocron
    /// agent can answer "which chunks reference this entity's wiki page" in O(log N) — the
    /// canonical "what links here" signal, exact and prose-aware.
    ///
    /// Chunk text is markdown converted from the article HTML, so prose links are markdown
    /// (<c>[Text](https://starwars.fandom.com/wiki/Page "Title")</c>) and only tables keep
    /// raw <c>&lt;a href="..."&gt;</c> anchors; both are read. Each URL is put in the form
    /// <c>raw.pages.wikiUrl</c> and <c>kg.nodes.wikiUrl</c> use (see
    /// <see cref="CanonicalWikiUrl"/>), so a link matches the node's stored URL by equality.
    /// Non-article namespaces (File:, Category:, Special:, …) are dropped.
    ///
    /// Scoped to <c>starwars.fandom.com/wiki/</c> URLs to keep the index size bounded;
    /// other absolute links (external citations, Wikipedia, etc.) aren't useful here.
    /// Migration <c>0025-chunk-links-markdown</c> mirrors this function in JavaScript —
    /// change both together.
    /// </summary>
    public static List<string> ExtractWikiLinks(string text)
    {
        if (string.IsNullOrEmpty(text))
            return [];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>();
        foreach (Match m in WikiLinkRegex().Matches(text))
        {
            var raw = m.Groups["html"].Success ? m.Groups["html"].Value : m.Groups["md"].Value;
            var url = CanonicalWikiUrl(raw);
            if (url is not null && seen.Add(url))
                result.Add(url);
        }
        return result;
    }

    /// <summary>
    /// Wookieepedia link → the URL form <c>PageDownloader</c> stores on <c>raw.pages.wikiUrl</c>
    /// (and Phase 5 copies to <c>kg.nodes.wikiUrl</c>): <c>WikiBase + Uri.EscapeDataString(title)</c>.
    /// The path is URL-decoded first (markdown links encode parentheses as <c>%28</c>, HTML
    /// hrefs keep them literal; both keep a sub-page slash literal), then the <c>#fragment</c>
    /// is dropped and the title re-encoded. Returns null for a link that isn't an article:
    /// no <c>/wiki/</c> path, an empty title, or a non-article namespace.
    /// </summary>
    public static string? CanonicalWikiUrl(string? href)
    {
        if (href is null || !href.StartsWith(WikiBase, StringComparison.Ordinal))
            return null;
        var path = href[WikiBase.Length..];
        var hash = path.IndexOf('#');
        if (hash >= 0)
            path = path[..hash];
        var title = Uri.UnescapeDataString(path);
        if (title.Length == 0)
            return null;
        var colon = title.IndexOf(':');
        if (colon > 0 && NonArticleNamespaces.Contains(title[..colon]))
            return null;
        return WikiBase + Uri.EscapeDataString(title);
    }

    const string WikiBase = "https://starwars.fandom.com/wiki/";

    /// <summary>
    /// MediaWiki namespaces that never name an article (and so never a KG node). A colon
    /// alone doesn't mean a namespace: <c>Star_Wars:_Episode_IV_A_New_Hope</c> is an article.
    /// </summary>
    static readonly HashSet<string> NonArticleNamespaces = new(StringComparer.OrdinalIgnoreCase)
    {
        "File",
        "Image",
        "Category",
        "Special",
        "Template",
        "Template_talk",
        "Help",
        "Wookieepedia",
        "Wookieepedia_talk",
        "User",
        "User_talk",
        "User_blog",
        "Talk",
        "Forum",
        "MediaWiki",
        "Module",
        "Message_Wall",
        "Board",
        "Thread",
        "Category_talk",
        "File_talk",
    };

    static bool IsQuotaOrRateLimit(Exception ex) =>
        ex.Message.Contains("429", StringComparison.Ordinal)
        || ex.Message.Contains("insufficient_quota", StringComparison.OrdinalIgnoreCase)
        || ex.Message.Contains("rate_limit", StringComparison.OrdinalIgnoreCase)
        || (ex.InnerException != null && IsQuotaOrRateLimit(ex.InnerException));

    static bool IsApiError(Exception ex) =>
        ex.GetType().Name.Contains("ClientResult", StringComparison.OrdinalIgnoreCase)
        || ex.Message.Contains("HTTP", StringComparison.OrdinalIgnoreCase)
        || (ex.InnerException != null && IsApiError(ex.InnerException));

    [GeneratedRegex(@"^#{2,4}\s+", RegexOptions.Multiline)]
    private static partial Regex HeadingSplitRegex();

    [GeneratedRegex(@"^#{2,4}\s+(.+)$", RegexOptions.Multiline)]
    private static partial Regex HeadingMatchRegex();

    [GeneratedRegex(@"\[!\[[^\]]*\]\(data:image[^\)]*\)\]\([^\)]*\)")]
    private static partial Regex Base64ImageRegex();

    [GeneratedRegex(@"data:image/[^)\s]+")]
    private static partial Regex DataUriRegex();

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex ExcessiveWhitespaceRegex();

    /// <summary>
    /// One pass over a chunk for both link shapes. <c>html</c>: the URL inside
    /// <c>href="https://starwars.fandom.com/wiki/..."</c>, quote-bounded so the hundreds of
    /// anchors in an "Appearances" table iterate cheaply. <c>md</c>: the URL of a markdown
    /// link <c>](https://starwars.fandom.com/wiki/... "optional title")</c>, ending at
    /// whitespace or the closing parenthesis; one level of balanced literal parentheses
    /// is allowed so <c>Ahsoka_Tano_(episode)</c> is not cut short.
    /// </summary>
    [GeneratedRegex("href=\"(?<html>https://starwars\\.fandom\\.com/wiki/[^\"]+)\"|\\]\\((?<md>https://starwars\\.fandom\\.com/wiki/(?:[^\\s()\"]|\\([^\\s()\"]*\\))+)")]
    private static partial Regex WikiLinkRegex();
}
