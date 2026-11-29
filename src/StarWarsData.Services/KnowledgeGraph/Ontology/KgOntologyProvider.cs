using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MongoDB.Driver;
using StarWarsData.Models;

namespace StarWarsData.Services.KnowledgeGraph.Ontology;

/// <summary>
/// Agent-facing modes of the ontology prototype (<see cref="SettingsOptions.AgentOntologyMode"/>).
/// </summary>
[Flags]
public enum AgentOntologyMode
{
    Off = 0,
    Card = 1,
    Paths = 2,
    CardAndPaths = Card | Paths,
}

/// <summary>
/// Reads the newest <see cref="KgOntology"/> from <c>kg.ontology</c> and keeps it in memory
/// (spec 048). Mongo is the source of truth, memory the cache: the ontology only changes on a KG
/// rebuild, so one read per process (refreshed every <see cref="Lifetime"/>) is enough. When the
/// collection is empty — a database restored before the ontology existed — it builds one from
/// <c>kg.*</c> in memory and does not write it (runtime never writes derived KG data).
/// </summary>
public sealed class KgOntologyProvider(IMongoClient mongoClient, IOptions<SettingsOptions> settings, ILogger<KgOntologyProvider>? logger = null)
{
    static readonly TimeSpan Lifetime = TimeSpan.FromHours(6);
    readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;
    readonly SemaphoreSlim _gate = new(1, 1);
    (DateTime At, KgOntology Value)? _cached;

    public static AgentOntologyMode ParseMode(string? value) => Enum.TryParse<AgentOntologyMode>(value, ignoreCase: true, out var mode) ? mode : AgentOntologyMode.Off;

    public async Task<KgOntology> GetAsync(CancellationToken ct = default)
    {
        if (_cached is { } hit && DateTime.UtcNow - hit.At < Lifetime)
            return hit.Value;
        await _gate.WaitAsync(ct);
        try
        {
            if (_cached is { } again && DateTime.UtcNow - again.At < Lifetime)
                return again.Value;
            var db = mongoClient.GetDatabase(settings.Value.DatabaseName);
            var stored = await LoadLatestAsync(db, ct);
            var value = stored ?? await KgOntologyBuilder.BuildFromDatabaseAsync(db, ct);
            if (stored is null)
                _logger.LogInformation("kg.ontology is empty; built the ontology in memory ({Classes} classes, {Relations} relations)", value.Classes.Count, value.Relations.Count);
            _cached = (DateTime.UtcNow, value);
            return value;
        }
        finally
        {
            _gate.Release();
        }
    }

    public static async Task<KgOntology?> LoadLatestAsync(IMongoDatabase db, CancellationToken ct = default) =>
        await db.GetCollection<KgOntology>(Collections.KgOntology).Find(o => o.SchemaVersion == KgOntology.CurrentSchemaVersion).SortByDescending(o => o.BuiltAt).Limit(1).FirstOrDefaultAsync(ct);

    /// <summary>
    /// Writes a build to <c>kg.ontology</c> and keeps the newest <paramref name="keep"/> documents.
    /// Called by the ETL side (Phase 5 in the proposed design; a manual Agent-tier test in the prototype).
    /// </summary>
    public static async Task SaveAsync(IMongoDatabase db, KgOntology ontology, int keep = 5, CancellationToken ct = default)
    {
        if (db.DatabaseNamespace.DatabaseName.Contains("prod", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The ontology prototype never writes to a production database (Principle II).");
        var col = db.GetCollection<KgOntology>(Collections.KgOntology);
        await col.ReplaceOneAsync(o => o.Id == ontology.Id, ontology, new ReplaceOptions { IsUpsert = true }, ct);
        var old = await col.Find(FilterDefinition<KgOntology>.Empty).SortByDescending(o => o.BuiltAt).Skip(keep).Project(o => o.Id).ToListAsync(ct);
        if (old.Count > 0)
            await col.DeleteManyAsync(o => old.Contains(o.Id), ct);
    }
}
