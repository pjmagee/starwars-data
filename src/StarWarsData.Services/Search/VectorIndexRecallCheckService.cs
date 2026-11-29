using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using StarWarsData.Models;
using StarWarsData.Models.Entities;

namespace StarWarsData.Services;

/// <summary>
/// The recall gate of the spec 047 zero-downtime index switch, runnable on any environment from
/// Admin without OpenAI spend. It samples stored chunk embeddings as query vectors, takes exact
/// (ENN) search on the baseline index as ground truth, and reports recall@10 and latency for the
/// baseline at the pre-047 <c>numCandidates</c> (limit × 20) and for the candidate at
/// <c>limit × Settings.VectorNumCandidatesMultiplier</c>. The query chunk itself is excluded from
/// every result list, so the self-match does not inflate recall.
///
/// Exact search reads every full-precision vector, so each ground-truth query costs seconds while
/// the page cache is cold; keep the sample small (default 40) on the shared server.
/// The result is saved in <c>admin.migration_state</c> (<c>_id: vector-index-recall</c>).
/// </summary>
public class VectorIndexRecallCheckService
{
    internal const string ResultId = "vector-index-recall";
    const int Limit = 10;
    const int BaselineMultiplier = 20;

    readonly IMongoCollection<BsonDocument> _chunks;
    readonly IMongoCollection<BsonDocument> _state;
    readonly ILogger<VectorIndexRecallCheckService> _logger;
    readonly int _multiplier;

    public VectorIndexRecallCheckService(IMongoClient mongoClient, IOptions<SettingsOptions> settings, ILogger<VectorIndexRecallCheckService> logger)
    {
        var db = mongoClient.GetDatabase(settings.Value.DatabaseName);
        _chunks = db.GetCollection<BsonDocument>(Collections.SearchChunks);
        _state = db.GetCollection<BsonDocument>(Collections.MigrationState);
        _logger = logger;
        _multiplier = Math.Max(1, settings.Value.VectorNumCandidatesMultiplier);
    }

    /// <summary>Run the comparison and save it. Returns the saved result document.</summary>
    public async Task<BsonDocument> RunAsync(string candidateIndex, string baselineIndex, int sampleSize, CancellationToken ct = default)
    {
        sampleSize = Math.Clamp(sampleSize, 5, 200);
        var started = DateTime.UtcNow;
        var samples = await _chunks.Aggregate().Sample(sampleSize).Project(Builders<BsonDocument>.Projection.Include(ArticleChunkBsonFields.Embedding)).ToListAsync(ct);

        double baseRecall = 0,
            candRecall = 0;
        var baseLat = new List<long>();
        var candLat = new List<long>();
        var exactLat = new List<long>();
        var n = 0;

        // Pass 1: ANN on both indexes, timed, alternating which goes first. Exact search runs
        // afterwards because it scans the baseline's full-precision vectors and would leave them
        // hot in the page cache, biasing the latency comparison towards the baseline.
        var candidateNumCandidates = SemanticSearchService.NumCandidatesFor(Limit + 1, _multiplier);
        var queries = new List<(BsonArray Query, BsonValue Self, List<BsonValue> Baseline, List<BsonValue> Candidate)>();
        foreach (var sample in samples)
        {
            ct.ThrowIfCancellationRequested();
            var vector = EmbeddingVectorBson.Decode(sample[ArticleChunkBsonFields.Embedding]);
            if (vector.Length == 0)
                continue;
            var query = new BsonArray(vector.Select(f => (double)f));
            var self = sample[MongoFields.Id];
            List<BsonValue> baseline,
                candidate;
            long tBase,
                tCand;
            if (queries.Count % 2 == 0)
            {
                (baseline, tBase) = await SearchAsync(baselineIndex, query, self, Limit * BaselineMultiplier, ct);
                (candidate, tCand) = await SearchAsync(candidateIndex, query, self, candidateNumCandidates, ct);
            }
            else
            {
                (candidate, tCand) = await SearchAsync(candidateIndex, query, self, candidateNumCandidates, ct);
                (baseline, tBase) = await SearchAsync(baselineIndex, query, self, Limit * BaselineMultiplier, ct);
            }
            baseLat.Add(tBase);
            candLat.Add(tCand);
            queries.Add((query, self, baseline, candidate));
        }

        // Pass 2: exact ground truth on the baseline.
        foreach (var (query, self, baseline, candidate) in queries)
        {
            ct.ThrowIfCancellationRequested();
            var (truth, tExact) = await SearchAsync(baselineIndex, query, self, numCandidates: null, ct);
            if (truth.Count == 0)
                continue;
            baseRecall += Overlap(baseline, truth);
            candRecall += Overlap(candidate, truth);
            exactLat.Add(tExact);
            n++;
        }

        var result = new BsonDocument
        {
            { MongoFields.Id, ResultId },
            { "candidateIndex", candidateIndex },
            { "baselineIndex", baselineIndex },
            { "queries", n },
            { "baselineNumCandidates", Limit * BaselineMultiplier },
            { "candidateNumCandidates", candidateNumCandidates },
            { "baselineRecall10", n == 0 ? 0 : Math.Round(baseRecall / n, 4) },
            { "candidateRecall10", n == 0 ? 0 : Math.Round(candRecall / n, 4) },
            { "baselineP95Ms", Percentile(baseLat, 95) },
            { "candidateP95Ms", Percentile(candLat, 95) },
            { "baselineP50Ms", Percentile(baseLat, 50) },
            { "candidateP50Ms", Percentile(candLat, 50) },
            { "exactP50Ms", Percentile(exactLat, 50) },
            { "startedAt", started },
            { "finishedAt", DateTime.UtcNow },
        };
        await _state.ReplaceOneAsync(Builders<BsonDocument>.Filter.Eq(MongoFields.Id, ResultId), result, new ReplaceOptions { IsUpsert = true }, CancellationToken.None);
        _logger.LogInformation("Vector index recall check: {Result}", result.ToJson());
        return result;
    }

    /// <summary>The last saved comparison, or null.</summary>
    public async Task<BsonDocument?> GetLastResultAsync(CancellationToken ct = default) => await _state.Find(Builders<BsonDocument>.Filter.Eq(MongoFields.Id, ResultId)).FirstOrDefaultAsync(ct);

    async Task<(List<BsonValue> Ids, long Ms)> SearchAsync(string index, BsonArray query, BsonValue self, int? numCandidates, CancellationToken ct)
    {
        var search = new BsonDocument
        {
            { "index", index },
            { "path", ArticleChunkBsonFields.Embedding },
            { "queryVector", query },
            { "limit", Limit + 1 },
        };
        if (numCandidates is null)
            search["exact"] = true;
        else
            search["numCandidates"] = numCandidates.Value;

        var sw = Stopwatch.StartNew();
        var docs = await _chunks
            .Aggregate<BsonDocument>(new[] { new BsonDocument("$vectorSearch", search), new BsonDocument("$project", new BsonDocument(MongoFields.Id, 1)) }, cancellationToken: ct)
            .ToListAsync(ct);
        sw.Stop();
        return (docs.Select(d => d[MongoFields.Id]).Where(id => id != self).Take(Limit).ToList(), sw.ElapsedMilliseconds);
    }

    internal static double Overlap(IReadOnlyCollection<BsonValue> found, IReadOnlyCollection<BsonValue> truth) => truth.Count == 0 ? 0 : (double)found.Count(truth.Contains) / truth.Count;

    internal static long Percentile(List<long> values, int p)
    {
        if (values.Count == 0)
            return 0;
        var sorted = values.OrderBy(v => v).ToList();
        return sorted[Math.Clamp((int)Math.Ceiling(p / 100.0 * sorted.Count) - 1, 0, sorted.Count - 1)];
    }
}
