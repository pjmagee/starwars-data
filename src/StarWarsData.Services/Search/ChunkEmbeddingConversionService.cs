using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using StarWarsData.Models;
using StarWarsData.Models.Entities;

namespace StarWarsData.Services;

/// <summary>
/// One-off conversion of <c>search.chunks.embedding</c> from the legacy BSON array of doubles to a
/// packed float32 binData vector (spec 047, issue #61). The floats are unchanged, so no re-embed is
/// needed and the vector index stays valid while it runs (mongot re-ingests each updated doc from
/// its change stream, and indexes both shapes).
///
/// Runs as an Admin Hangfire job rather than a <c>MongoDbMigrations</c> script: the migrations
/// container runs once at deploy, unthrottled, and the deploy waits on it; rewriting ~800k docs
/// (≈18 GB) on a server shared with the other environment needs throttling, a visible cursor and a
/// way to stop and resume, which a Hangfire job has.
///
/// Idempotent and resumable: it walks <c>_id</c> ranges in order, only touches docs whose
/// embedding is still an array (the update filter re-checks the type), and saves its cursor in
/// <c>admin.migration_state</c> after every batch.
/// </summary>
public class ChunkEmbeddingConversionService
{
    internal const string JobName = "chunk-embedding-float32";

    readonly IMongoCollection<BsonDocument> _chunks;
    readonly IMongoCollection<BsonDocument> _state;
    readonly ILogger<ChunkEmbeddingConversionService> _logger;
    readonly int _batchSize;
    readonly int _delayMs;
    readonly int _dimensions;

    public ChunkEmbeddingConversionService(IMongoClient mongoClient, IOptions<SettingsOptions> settings, ILogger<ChunkEmbeddingConversionService> logger)
    {
        var db = mongoClient.GetDatabase(settings.Value.DatabaseName);
        _chunks = db.GetCollection<BsonDocument>(Collections.SearchChunks);
        _state = db.GetCollection<BsonDocument>(Collections.MigrationState);
        _logger = logger;
        _batchSize = Math.Clamp(settings.Value.EmbeddingConversionBatchSize, 1, 5000);
        _delayMs = Math.Max(0, settings.Value.EmbeddingConversionBatchDelayMs);
        _dimensions = settings.Value.EmbeddingDimensions;
    }

    static readonly FilterDefinition<BsonDocument> IsArray = Builders<BsonDocument>.Filter.Type(ArticleChunkBsonFields.Embedding, BsonType.Array);

    /// <summary>
    /// Convert every array embedding to float32 binData. Resumes from the saved cursor unless
    /// <paramref name="fromStart"/> is set or the last run completed (a rerun then re-verifies the
    /// whole collection, which is cheap once it is converted).
    /// </summary>
    public async Task ConvertAllAsync(bool fromStart, CancellationToken ct = default)
    {
        var saved = await GetStatusAsync(ct);
        var resume = !fromStart && saved is { Completed: false, LastId: not null };
        ObjectId? lastId = resume ? ObjectId.Parse(saved!.LastId) : null;
        long scanned = resume ? saved!.Scanned : 0;
        long converted = resume ? saved!.Converted : 0;

        _logger.LogInformation("Embedding conversion: starting {Mode} (batch {Batch}, delay {Delay} ms)", resume ? $"from _id > {lastId}" : "from the start", _batchSize, _delayMs);
        var started = DateTime.UtcNow;

        while (!ct.IsCancellationRequested)
        {
            var filter = lastId is null ? IsArray : IsArray & Builders<BsonDocument>.Filter.Gt(MongoFields.Id, lastId.Value);
            var batch = await _chunks
                .Find(filter)
                .Sort(Builders<BsonDocument>.Sort.Ascending(MongoFields.Id))
                .Limit(_batchSize)
                .Project<BsonDocument>(Builders<BsonDocument>.Projection.Include(ArticleChunkBsonFields.Embedding))
                .ToListAsync(ct);

            if (batch.Count == 0)
            {
                await SaveAsync(lastId, scanned, converted, completed: true, ct);
                _logger.LogInformation("Embedding conversion: complete — {Scanned} scanned, {Converted} converted in {Elapsed}", scanned, converted, DateTime.UtcNow - started);
                return;
            }

            var writes = new List<WriteModel<BsonDocument>>(batch.Count);
            foreach (var doc in batch)
            {
                var vector = EmbeddingVectorBson.Decode(doc[ArticleChunkBsonFields.Embedding]);
                if (vector.Length != _dimensions)
                {
                    _logger.LogWarning("Embedding conversion: chunk {Id} has {Length} dims, expected {Expected}; left as is", doc[MongoFields.Id], vector.Length, _dimensions);
                    continue;
                }
                writes.Add(
                    new UpdateOneModel<BsonDocument>(
                        Builders<BsonDocument>.Filter.Eq(MongoFields.Id, doc[MongoFields.Id]) & IsArray,
                        Builders<BsonDocument>.Update.Set(ArticleChunkBsonFields.Embedding, EmbeddingVectorBson.Encode(vector, EmbeddingStorageFormats.Float32))
                    )
                );
            }

            if (writes.Count > 0)
            {
                var result = await _chunks.BulkWriteAsync(writes, new BulkWriteOptions { IsOrdered = false }, ct);
                converted += result.ModifiedCount;
            }

            scanned += batch.Count;
            lastId = batch[^1][MongoFields.Id].AsObjectId;
            await SaveAsync(lastId, scanned, converted, completed: false, ct);

            if (scanned % (_batchSize * 20) < _batchSize)
                _logger.LogInformation("Embedding conversion: {Scanned} scanned, {Converted} converted, cursor {LastId}", scanned, converted, lastId);

            if (_delayMs > 0)
                await Task.Delay(_delayMs, ct);
        }

        _logger.LogInformation("Embedding conversion: cancelled at cursor {LastId} ({Converted} converted); rerun to resume", lastId, converted);
    }

    /// <summary>Saved cursor and counters of the conversion, or null if it never ran.</summary>
    public async Task<EmbeddingConversionStatus?> GetStatusAsync(CancellationToken ct = default)
    {
        var doc = await _state.Find(Builders<BsonDocument>.Filter.Eq(MongoFields.Id, JobName)).FirstOrDefaultAsync(ct);
        if (doc is null)
            return null;
        return new EmbeddingConversionStatus(
            LastId: doc.GetValue("lastId", BsonNull.Value) is BsonObjectId oid ? oid.Value.ToString() : null,
            Scanned: doc.GetValue("scanned", 0L).ToInt64(),
            Converted: doc.GetValue("converted", 0L).ToInt64(),
            Completed: doc.GetValue("completed", false).ToBoolean(),
            UpdatedAt: doc.GetValue("updatedAt", BsonNull.Value) is BsonDateTime dt ? dt.ToUniversalTime() : null
        );
    }

    Task SaveAsync(ObjectId? lastId, long scanned, long converted, bool completed, CancellationToken ct) =>
        _state.ReplaceOneAsync(
            Builders<BsonDocument>.Filter.Eq(MongoFields.Id, JobName),
            new BsonDocument
            {
                { MongoFields.Id, JobName },
                { "lastId", lastId is null ? BsonNull.Value : lastId.Value },
                { "scanned", scanned },
                { "converted", converted },
                { "completed", completed },
                { "updatedAt", DateTime.UtcNow },
            },
            new ReplaceOptions { IsUpsert = true },
            CancellationToken.None // always record the cursor, even when the job is being cancelled
        );
}
