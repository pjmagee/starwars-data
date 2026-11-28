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
    readonly IEmbeddingGenerator<string, Embedding<float>> _embedder;
    readonly OpenAiStatusService _aiStatus;
    readonly int _embeddingDimensions;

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
        _embedder = embedder;
        _aiStatus = aiStatus;
        _embeddingDimensions = settings.Value.EmbeddingDimensions;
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

    /// <summary>The original per-input path: up to 3 attempts, truncating by 40% on each token-limit error.</summary>
    async Task<Embedding<float>?> EmbedSingleWithTruncationAsync(string text, int index, int pageId, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                var result = await _embedder.GenerateAsync([text], cancellationToken: ct);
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

    /// <summary>
    /// Process all pages that haven't been chunked yet.
    /// </summary>
    public async Task ProcessAllAsync(CancellationToken ct = default)
    {
        _logger.LogInformation("Article chunking: starting full processing run");

        // Find pageIds that already have chunks
        var existingPageIds = await _chunks.Distinct(c => c.PageId, FilterDefinition<ArticleChunk>.Empty, cancellationToken: ct).ToListAsync(ct);

        var existingSet = new HashSet<int>(existingPageIds);

        // Get all eligible pages that haven't been chunked
        var candidates = await _pages
            .Find(BuildEligibleFilter())
            .Project(
                new BsonDocument
                {
                    { MongoFields.Id, 1 },
                    { PageBsonFields.Title, 1 },
                    { PageBsonFields.WikiUrl, 1 },
                    { "content", 1 },
                    { PageBsonFields.Continuity, 1 },
                    { PageBsonFields.Realm, 1 },
                    { "infobox.Template", 1 },
                }
            )
            .ToListAsync(ct);

        var batch = candidates.Where(d => !existingSet.Contains(d[MongoFields.Id].AsInt32)).ToList();

        _logger.LogInformation("Article chunking: {Count} pages to process", batch.Count);

        int totalChunks = 0;
        int processed = 0;
        int failed = 0;
        int consecutiveApiErrors = 0;

        foreach (var doc in batch)
        {
            if (ct.IsCancellationRequested)
                break;

            var pageId = doc[MongoFields.Id].AsInt32;
            var title = doc.Contains(PageBsonFields.Title) ? doc[PageBsonFields.Title].AsString : $"Page {pageId}";
            var wikiUrl = doc.Contains(PageBsonFields.WikiUrl) && !doc[PageBsonFields.WikiUrl].IsBsonNull ? doc[PageBsonFields.WikiUrl].AsString : "";

            try
            {
                var content = doc["content"].AsString;
                if (string.IsNullOrWhiteSpace(content))
                {
                    processed++;
                    continue;
                }

                var template =
                    doc.Contains(PageBsonFields.Infobox) && doc[PageBsonFields.Infobox].AsBsonDocument.Contains(InfoboxBsonFields.Template)
                        ? RecordService.SanitizeTemplateName(doc[PageBsonFields.Infobox][InfoboxBsonFields.Template].AsString)
                        : KgNodeTypes.Unknown;

                var continuity =
                    doc.Contains(PageBsonFields.Continuity) && !doc[PageBsonFields.Continuity].IsBsonNull
                        ? Enum.TryParse<Continuity>(doc[PageBsonFields.Continuity].AsString, true, out var c)
                            ? c
                            : Continuity.Unknown
                        : Continuity.Unknown;

                var realm =
                    doc.Contains(PageBsonFields.Realm) && !doc[PageBsonFields.Realm].IsBsonNull
                        ? Enum.TryParse<Realm>(doc[PageBsonFields.Realm].AsString, true, out var u)
                            ? u
                            : Realm.Unknown
                        : Realm.Unknown;

                // Split content into chunks
                var sections = SplitByMarkdownHeadings(content);
                var chunks = new List<(string heading, string text)>();

                foreach (var (heading, text) in sections)
                {
                    var cleaned = StripBoilerplate(text);
                    if (string.IsNullOrWhiteSpace(cleaned) || cleaned.Length < MinChunkChars)
                        continue;

                    if (cleaned.Length <= MaxChunkChars)
                    {
                        chunks.Add((heading, cleaned));
                    }
                    else
                    {
                        // Sub-split large sections by paragraph with overlap
                        foreach (var subChunk in SplitByParagraph(cleaned))
                        {
                            chunks.Add((heading, subChunk));
                        }
                    }
                }

                if (chunks.Count == 0)
                {
                    processed++;
                    continue;
                }

                // Hard-truncate any oversized chunks before embedding
                for (int ci = 0; ci < chunks.Count; ci++)
                {
                    var (h, t) = chunks[ci];
                    if (t.Length > MaxChunkChars)
                        chunks[ci] = (h, t[..MaxChunkChars]);
                }

                // Prepare texts for embedding (prepend title + heading for context)
                var embeddingTexts = chunks.Select(ch => string.IsNullOrWhiteSpace(ch.heading) ? $"{title}: {ch.text}" : $"{title} — {ch.heading}: {ch.text}").ToList();

                // Embed in batches (many inputs per /v1/embeddings call); falls back to the
                // per-input truncate-and-retry path when a batch hits a token-limit error.
                var embedded = await EmbedBatchedAsync(embeddingTexts, pageId, ct);
                var allEmbeddings = embedded.Select(e => e ?? new Embedding<float>(new float[_embeddingDimensions])).ToList();

                // Build chunk documents, skipping any that failed to embed
                var chunkDocs = new List<ArticleChunk>();
                for (int i = 0; i < chunks.Count; i++)
                {
                    var vec = allEmbeddings[i].Vector.ToArray();
                    // Skip zero-vector placeholders (failed embeddings)
                    if (vec.All(v => v == 0f))
                        continue;

                    chunkDocs.Add(
                        new ArticleChunk
                        {
                            PageId = pageId,
                            Title = title,
                            WikiUrl = wikiUrl,
                            Heading = chunks[i].heading,
                            Section = chunks[i].heading.Replace(' ', '_'),
                            ChunkIndex = i,
                            Text = chunks[i].text,
                            Type = template,
                            Continuity = continuity,
                            Realm = realm,
                            Embedding = vec,
                            Links = ExtractWikiLinks(chunks[i].text),
                            ContentHash = ComputeContentHash(chunks[i].text),
                        }
                    );
                }

                await _chunks.InsertManyAsync(chunkDocs, cancellationToken: ct);
                totalChunks += chunkDocs.Count;
                processed++;
                consecutiveApiErrors = 0; // Reset on success

                if (processed % 50 == 0)
                    _logger.LogInformation("Article chunking progress: {Processed}/{Total} pages, {Chunks} chunks created", processed, batch.Count, totalChunks);
            }
            catch (Exception ex) when (IsQuotaOrRateLimit(ex))
            {
                consecutiveApiErrors++;
                _aiStatus.RecordError("Embeddings", ex);
                _logger.LogWarning(ex, "API quota/rate limit hit on page {PageId} ({ConsecutiveErrors} consecutive). Stopping run to avoid wasting requests.", pageId, consecutiveApiErrors);
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to chunk page {PageId}: {Title}", pageId, title);
                failed++;
                if (IsApiError(ex))
                {
                    consecutiveApiErrors++;
                    if (consecutiveApiErrors >= 5)
                    {
                        _logger.LogWarning("Stopping chunking run after {Count} consecutive API errors", consecutiveApiErrors);
                        break;
                    }
                }
                else
                {
                    consecutiveApiErrors = 0;
                }
            }
        }

        _logger.LogInformation("Article chunking complete: {Processed} pages processed, {Failed} failed, {Chunks} chunks created", processed, failed, totalChunks);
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
    /// Create a vector search index on the chunks collection.
    /// </summary>
    public async Task CreateVectorIndexAsync(CancellationToken ct = default)
    {
        var vectorDef = new BsonDocument
        {
            {
                "fields",
                new BsonArray
                {
                    new BsonDocument
                    {
                        { "type", "vector" },
                        { "path", ArticleChunkBsonFields.Embedding },
                        { "numDimensions", _embeddingDimensions },
                        { "similarity", "cosine" },
                    },
                    new BsonDocument { { "type", "filter" }, { "path", ArticleChunkBsonFields.Type } },
                    new BsonDocument { { "type", "filter" }, { "path", ArticleChunkBsonFields.Continuity } },
                    new BsonDocument { { "type", "filter" }, { "path", ArticleChunkBsonFields.Realm } },
                }
            },
        };

        var model = new CreateSearchIndexModel(name: "chunks_vector_index", type: SearchIndexType.VectorSearch, definition: vectorDef);

        await _chunks.SearchIndexes.CreateOneAsync(model, ct);
        _logger.LogInformation("Vector search index created on chunks collection");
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
    /// Pulls every Wookieepedia <c>&lt;a href="..."&gt;</c> URL out of a chunk's HTML and
    /// dedupes the result. Stored on <see cref="ArticleChunk.Links"/> with a multikey index
    /// so the Holocron agent can answer "which chunks reference this entity's wiki page" in
    /// O(log N) — the canonical "what links here" signal, exact and prose-aware.
    ///
    /// Scoped to <c>starwars.fandom.com/wiki/</c> URLs to keep the index size bounded;
    /// other absolute hrefs (external citations, Wikipedia, etc.) aren't useful here.
    /// </summary>
    public static List<string> ExtractWikiLinks(string text)
    {
        if (string.IsNullOrEmpty(text))
            return [];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in WikiLinkRegex().Matches(text))
        {
            if (m.Groups.Count > 1 && m.Groups[1].Success)
                seen.Add(m.Groups[1].Value);
        }
        return [.. seen];
    }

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
    /// Captures the URL inside <c>&lt;a href="https://starwars.fandom.com/wiki/..."&gt;</c>.
    /// Stops at the closing quote — chunks routinely contain hundreds of these in
    /// "Appearances" sections so the regex must be quote-bounded for cheap iteration.
    /// </summary>
    [GeneratedRegex("href=\"(https://starwars\\.fandom\\.com/wiki/[^\"]+)\"")]
    private static partial Regex WikiLinkRegex();
}
