using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using StarWarsData.Models;
using StarWarsData.Models.Entities;

namespace StarWarsData.Services.AI.Agents.Holocron;

/// <summary>
/// Decides which Holocron enrichments are Active vs Stale from their evidence (issue #69).
/// The rule itself lives in <see cref="HolocronEvidenceCheck"/>; this service loads the current
/// state it needs (cited chunks, <c>raw.pages</c> metadata and, only when required, page text),
/// applies it, and writes the status changes plus <c>kg.events</c> entries.
///
/// <list type="bullet">
///   <item><see cref="RunSweepAsync"/>: the daily sweep over Active enrichments (start of the 06:00 Holocron pass).</item>
///   <item><see cref="ReevaluateStaleAsync"/>: one-off / on-demand re-check of Stale enrichments; reactivates the
///         ones whose evidence still holds. Idempotent, dry-run by default.</item>
/// </list>
///
/// Reads <c>raw.pages</c> rather than <c>search.chunks</c> as the reference text, so the sweep
/// is correct whether or not the 05:00 chunking job has re-chunked the pages the 03:00 wiki
/// sync changed (the sync deletes a changed page's chunks).
/// </summary>
public sealed class HolocronStalenessService
{
    public const string SweepTrigger = "phase1-staleness";
    public const string ReevaluationTrigger = "staleness-reevaluation";

    const int PageTextBatchSize = 100;

    readonly IMongoCollection<NodeEnrichment> _nodeEnrichments;
    readonly IMongoCollection<EdgeEnrichment> _edgeEnrichments;
    readonly IMongoCollection<HolocronEvent> _events;
    readonly IMongoCollection<GraphNode> _nodes;
    readonly IMongoCollection<ArticleChunk> _chunks;
    readonly IMongoCollection<BsonDocument> _pages;
    readonly ILogger<HolocronStalenessService> _logger;

    public HolocronStalenessService(IMongoClient mongoClient, IOptions<SettingsOptions> settings, ILogger<HolocronStalenessService> logger)
    {
        var db = mongoClient.GetDatabase(settings.Value.DatabaseName);
        _nodeEnrichments = db.GetCollection<NodeEnrichment>(Collections.KgEnrichments);
        _edgeEnrichments = db.GetCollection<EdgeEnrichment>(Collections.KgEdgeEnrichments);
        _events = db.GetCollection<HolocronEvent>(Collections.KgEvents);
        _nodes = db.GetCollection<GraphNode>(Collections.KgNodes);
        _chunks = db.GetCollection<ArticleChunk>(Collections.SearchChunks);
        _pages = db.GetCollection<BsonDocument>(Collections.Pages);
        _logger = logger;
    }

    // ── Daily sweep ────────────────────────────────────────────────────────

    /// <summary>
    /// Check every Active enrichment. Orphans (target node / endpoint gone from <c>kg.nodes</c>)
    /// and enrichments whose evidence no longer holds flip to Stale with a reason; everything
    /// else is left alone. With <paramref name="dryRun"/> nothing is written.
    /// </summary>
    public async Task<StalenessSweepSummary> RunSweepAsync(bool dryRun = false, CancellationToken ct = default)
    {
        var nodes = await _nodeEnrichments.Find(e => e.Status == EnrichmentStatus.Active).ToListAsync(ct);
        var edges = await _edgeEnrichments.Find(e => e.Status == EnrichmentStatus.Active).ToListAsync(ct);
        if (nodes.Count == 0 && edges.Count == 0)
        {
            _logger.LogInformation("HolocronStaleness: sweep — no active enrichments.");
            return new StalenessSweepSummary(0, 0, 0, dryRun);
        }

        var state = await LoadStateAsync(nodes.Select(n => (n.Evidence, n.CreatedAt)).Concat(edges.Select(e => (e.Evidence, e.CreatedAt))), ct);
        var existing = await ExistingNodeIdsAsync(nodes.Select(n => n.PageId).Concat(edges.SelectMany(e => new[] { e.FromId, e.ToId })), ct);

        var now = DateTime.UtcNow;
        var reasons = new Dictionary<string, int>(StringComparer.Ordinal);
        var nodeUpdates = new List<WriteModel<NodeEnrichment>>();
        var edgeUpdates = new List<WriteModel<EdgeEnrichment>>();
        var events = new List<HolocronEvent>();

        foreach (var en in nodes)
        {
            var verdict = HolocronEvidenceCheck.Check(en.Evidence, en.CreatedAt, state.Chunks, state.Pages);
            var reason = HolocronEvidenceCheck.SweepReason(existing.Contains(en.PageId), HolocronStaleReasons.PageDeleted, verdict);
            if (reason is null)
                continue;
            Count(reasons, reason);
            nodeUpdates.Add(StaleUpdate<NodeEnrichment>(en.Id, reason, now));
            events.Add(NodeEvent(en, StaleEventType(reason), reason, $"Enrichment for `{en.FieldPath}` on PageId={en.PageId} marked stale: {Describe(reason)}.", SweepTrigger));
        }

        foreach (var en in edges)
        {
            var verdict = HolocronEvidenceCheck.Check(en.Evidence, en.CreatedAt, state.Chunks, state.Pages);
            var reason = HolocronEvidenceCheck.SweepReason(existing.Contains(en.FromId) && existing.Contains(en.ToId), HolocronStaleReasons.EndpointDeleted, verdict);
            if (reason is null)
                continue;
            Count(reasons, reason);
            edgeUpdates.Add(StaleUpdate<EdgeEnrichment>(en.Id, reason, now));
            events.Add(EdgeEvent(en, StaleEventType(reason), reason, $"Edge enrichment `{en.Label}` ({en.FromId}→{en.ToId}) marked stale: {Describe(reason)}.", SweepTrigger));
        }

        if (!dryRun)
        {
            if (nodeUpdates.Count > 0)
                await _nodeEnrichments.BulkWriteAsync(nodeUpdates, new BulkWriteOptions { IsOrdered = false }, ct);
            if (edgeUpdates.Count > 0)
                await _edgeEnrichments.BulkWriteAsync(edgeUpdates, new BulkWriteOptions { IsOrdered = false }, ct);
            if (events.Count > 0)
                await _events.InsertManyAsync(events, cancellationToken: ct);
        }

        var orphaned = reasons.GetValueOrDefault(HolocronStaleReasons.PageDeleted) + reasons.GetValueOrDefault(HolocronStaleReasons.EndpointDeleted);
        var summary = new StalenessSweepSummary(
            MarkedStale: events.Count - orphaned,
            MarkedOrphaned: orphaned,
            Total: nodes.Count + edges.Count,
            DryRun: dryRun,
            EvidenceChanged: reasons.GetValueOrDefault(HolocronStaleReasons.EvidenceChanged),
            EvidenceSourceDeleted: reasons.GetValueOrDefault(HolocronStaleReasons.EvidenceSourceDeleted)
        );
        _logger.LogInformation(
            "HolocronStaleness: sweep{DryRun} — {Total} active, {Stale} stale (evidence changed {Changed}, evidence source deleted {SourceDeleted}), {Orphaned} orphaned.",
            dryRun ? " (dry run)" : "",
            summary.Total,
            summary.MarkedStale,
            summary.EvidenceChanged,
            summary.EvidenceSourceDeleted,
            summary.MarkedOrphaned
        );
        return summary;
    }

    // ── Re-evaluation of Stale enrichments ────────────────────────────────

    /// <summary>
    /// Re-check every Stale enrichment with the evidence rule and set the ones that still hold
    /// back to Active, with an <see cref="HolocronEventType.EnrichmentReactivated"/> event. Never
    /// reactivates an orphan, an enrichment with <c>supersededBy</c> set, or one that a newer
    /// non-Rejected enrichment for the same target replaced (see
    /// <see cref="HolocronEvidenceCheck.ReplacedByNewer"/>). Rows that stay Stale are not
    /// touched. Idempotent: a second run finds nothing left to reactivate.
    /// </summary>
    public async Task<StaleReevaluationSummary> ReevaluateStaleAsync(bool dryRun = true, CancellationToken ct = default)
    {
        var nodes = await _nodeEnrichments.Find(e => e.Status == EnrichmentStatus.Stale).ToListAsync(ct);
        var edges = await _edgeEnrichments.Find(e => e.Status == EnrichmentStatus.Stale).ToListAsync(ct);

        var nodeKeys = nodes.Select(n => HolocronEvidenceCheck.NodeTargetKey(n.PageId, n.FieldPath)).ToHashSet(StringComparer.Ordinal);
        var nodeRivals =
            nodes.Count == 0
                ? []
                : await _nodeEnrichments
                    .Find(Builders<NodeEnrichment>.Filter.In(e => e.PageId, nodes.Select(n => n.PageId).Distinct()))
                    .Project(e => new
                    {
                        e.Id,
                        e.PageId,
                        e.FieldPath,
                        e.CreatedAt,
                        e.Status,
                    })
                    .ToListAsync(ct);
        var replacedNodes = HolocronEvidenceCheck.ReplacedByNewer(
            nodeRivals.Select(r => (r.Id, HolocronEvidenceCheck.NodeTargetKey(r.PageId, r.FieldPath), r.CreatedAt, r.Status)).Where(r => nodeKeys.Contains(r.Item2))
        );

        var edgeKeys = edges.Select(e => HolocronEvidenceCheck.EdgeTargetKey(e.FromId, e.ToId, e.Label, e.Operation)).ToHashSet(StringComparer.Ordinal);
        var edgeRivals =
            edges.Count == 0
                ? []
                : await _edgeEnrichments
                    .Find(Builders<EdgeEnrichment>.Filter.In(e => e.FromId, edges.Select(e => e.FromId).Distinct()))
                    .Project(e => new
                    {
                        e.Id,
                        e.FromId,
                        e.ToId,
                        e.Label,
                        e.Operation,
                        e.CreatedAt,
                        e.Status,
                    })
                    .ToListAsync(ct);
        var replacedEdges = HolocronEvidenceCheck.ReplacedByNewer(
            edgeRivals.Select(r => (r.Id, HolocronEvidenceCheck.EdgeTargetKey(r.FromId, r.ToId, r.Label, r.Operation), r.CreatedAt, r.Status)).Where(r => edgeKeys.Contains(r.Item2))
        );

        var state = await LoadStateAsync(nodes.Select(n => (n.Evidence, n.CreatedAt)).Concat(edges.Select(e => (e.Evidence, e.CreatedAt))), ct);
        var existing = await ExistingNodeIdsAsync(nodes.Select(n => n.PageId).Concat(edges.SelectMany(e => new[] { e.FromId, e.ToId })), ct);

        var now = DateTime.UtcNow;
        var nodeKept = new Dictionary<string, int>(StringComparer.Ordinal);
        var edgeKept = new Dictionary<string, int>(StringComparer.Ordinal);
        var nodeUpdates = new List<WriteModel<NodeEnrichment>>();
        var edgeUpdates = new List<WriteModel<EdgeEnrichment>>();
        var events = new List<HolocronEvent>();

        foreach (var en in nodes)
        {
            var verdict = HolocronEvidenceCheck.Check(en.Evidence, en.CreatedAt, state.Chunks, state.Pages);
            var blocker = HolocronEvidenceCheck.ReactivationBlocker(existing.Contains(en.PageId), replacedNodes.Contains(en.Id), !string.IsNullOrEmpty(en.SupersededBy), verdict);
            if (blocker is not null)
            {
                Count(nodeKept, blocker);
                continue;
            }
            nodeUpdates.Add(ReactivateUpdate<NodeEnrichment>(en.Id, now));
            events.Add(
                NodeEvent(
                    en,
                    HolocronEventType.EnrichmentReactivated,
                    HolocronStaleReasons.EvidenceHolds,
                    $"Enrichment for `{en.FieldPath}` on PageId={en.PageId} reactivated: its evidence still holds{PreviousReason(en.StaleReason)}.",
                    ReevaluationTrigger
                )
            );
        }

        foreach (var en in edges)
        {
            var verdict = HolocronEvidenceCheck.Check(en.Evidence, en.CreatedAt, state.Chunks, state.Pages);
            var blocker = HolocronEvidenceCheck.ReactivationBlocker(
                existing.Contains(en.FromId) && existing.Contains(en.ToId),
                replacedEdges.Contains(en.Id),
                !string.IsNullOrEmpty(en.SupersededBy),
                verdict
            );
            if (blocker is not null)
            {
                Count(edgeKept, blocker);
                continue;
            }
            edgeUpdates.Add(ReactivateUpdate<EdgeEnrichment>(en.Id, now));
            events.Add(
                EdgeEvent(
                    en,
                    HolocronEventType.EnrichmentReactivated,
                    HolocronStaleReasons.EvidenceHolds,
                    $"Edge enrichment `{en.Label}` ({en.FromId}→{en.ToId}) reactivated: its evidence still holds{PreviousReason(en.StaleReason)}.",
                    ReevaluationTrigger
                )
            );
        }

        if (!dryRun)
        {
            if (nodeUpdates.Count > 0)
                await _nodeEnrichments.BulkWriteAsync(nodeUpdates, new BulkWriteOptions { IsOrdered = false }, ct);
            if (edgeUpdates.Count > 0)
                await _edgeEnrichments.BulkWriteAsync(edgeUpdates, new BulkWriteOptions { IsOrdered = false }, ct);
            if (events.Count > 0)
                await _events.InsertManyAsync(events, cancellationToken: ct);
        }

        var summary = new StaleReevaluationSummary(
            DryRun: dryRun,
            NodeStale: nodes.Count,
            EdgeStale: edges.Count,
            NodeReactivated: nodeUpdates.Count,
            EdgeReactivated: edgeUpdates.Count,
            NodeKeptStale: nodeKept,
            EdgeKeptStale: edgeKept
        );
        _logger.LogInformation(
            "HolocronStaleness: re-evaluation{DryRun} — node {NodeReactivated}/{NodeStale} reactivated, edge {EdgeReactivated}/{EdgeStale} reactivated.",
            dryRun ? " (dry run)" : "",
            summary.NodeReactivated,
            summary.NodeStale,
            summary.EdgeReactivated,
            summary.EdgeStale
        );
        return summary;
    }

    // ── State loading ──────────────────────────────────────────────────────

    sealed record EvidenceState(Dictionary<string, EvidenceChunkState> Chunks, Dictionary<int, EvidencePageState> Pages);

    /// <summary>
    /// Load the cited chunks that still exist, <c>raw.pages.lastModified</c> for every page the
    /// evidence quotes, and the normalised text of only those pages some evidence item needs to
    /// read (edited after the enrichment was made and not settled by the chunk-hash shortcut).
    /// </summary>
    async Task<EvidenceState> LoadStateAsync(IEnumerable<(List<EnrichmentEvidence> Evidence, DateTime CreatedAt)> enrichments, CancellationToken ct)
    {
        var items = enrichments.SelectMany(e => e.Evidence.Select(ev => (Evidence: ev, e.CreatedAt))).ToList();

        var chunkIds = items.Select(i => i.Evidence.ChunkId).Where(id => !string.IsNullOrEmpty(id) && ObjectId.TryParse(id, out _)).Distinct().ToList();
        var chunks = new Dictionary<string, EvidenceChunkState>(StringComparer.Ordinal);
        if (chunkIds.Count > 0)
        {
            var found = await _chunks
                .Find(Builders<ArticleChunk>.Filter.In(c => c.Id, chunkIds!))
                .Project(c => new
                {
                    c.Id,
                    c.PageId,
                    c.ContentHash,
                })
                .ToListAsync(ct);
            foreach (var c in found)
                chunks[c.Id] = new EvidenceChunkState(c.Id, c.PageId, c.ContentHash);
        }

        var pageIds = items.Select(i => HolocronEvidenceCheck.SourcePageOf(i.Evidence, chunks)).Where(id => id is not null).Select(id => id!.Value).Distinct().ToList();
        var pages = new Dictionary<int, EvidencePageState>();
        if (pageIds.Count > 0)
        {
            var meta = await _pages
                .Find(Builders<BsonDocument>.Filter.In(MongoFields.Id, pageIds))
                .Project(new BsonDocument { { MongoFields.Id, 1 }, { PageBsonFields.LastModified, 1 } })
                .ToListAsync(ct);
            foreach (var doc in meta)
            {
                var lm = doc.TryGetValue(PageBsonFields.LastModified, out var v) && v.IsValidDateTime ? v.ToUniversalTime() : (DateTime?)null;
                pages[doc[MongoFields.Id].AsInt32] = new EvidencePageState(doc[MongoFields.Id].AsInt32, lm, null);
            }
        }

        var needText = items
            .Where(i => HolocronEvidenceCheck.NeedsPageText(i.Evidence, i.CreatedAt, chunks, pages))
            .Select(i => HolocronEvidenceCheck.SourcePageOf(i.Evidence, chunks)!.Value)
            .Distinct()
            .ToList();
        foreach (var batch in needText.Chunk(PageTextBatchSize))
        {
            var docs = await _pages
                .Find(Builders<BsonDocument>.Filter.In(MongoFields.Id, batch))
                .Project(
                    new BsonDocument
                    {
                        { MongoFields.Id, 1 },
                        { PageBsonFields.Content, 1 },
                        { PageBsonFields.InfoboxData, 1 },
                    }
                )
                .ToListAsync(ct);
            foreach (var doc in docs)
            {
                var id = doc[MongoFields.Id].AsInt32;
                pages[id] = pages[id] with { NormalizedText = HolocronEvidenceCheck.Normalize(PageText(doc)) };
            }
        }

        return new EvidenceState(chunks, pages);
    }

    /// <summary>Article markdown plus one "Label: values" line per infobox row (excerpts sometimes quote the infobox).</summary>
    internal static string PageText(BsonDocument doc)
    {
        var sb = new StringBuilder();
        if (doc.TryGetValue(PageBsonFields.Content, out var content) && content.IsString)
            sb.Append(content.AsString);
        if (doc.TryGetValue(PageBsonFields.Infobox, out var infobox) && infobox.IsBsonDocument && infobox.AsBsonDocument.TryGetValue(InfoboxBsonFields.Data, out var data) && data.IsBsonArray)
        {
            foreach (var row in data.AsBsonArray.OfType<BsonDocument>())
            {
                sb.Append('\n');
                if (row.TryGetValue(InfoboxBsonFields.Label, out var label) && label.IsString)
                    sb.Append(label.AsString).Append(": ");
                if (row.TryGetValue(InfoboxBsonFields.Values, out var values) && values.IsBsonArray)
                    sb.AppendJoin(' ', values.AsBsonArray.Where(x => x.IsString).Select(x => x.AsString));
            }
        }
        return sb.ToString();
    }

    async Task<HashSet<int>> ExistingNodeIdsAsync(IEnumerable<int> ids, CancellationToken ct)
    {
        var list = ids.Distinct().ToList();
        if (list.Count == 0)
            return [];
        var found = await _nodes.Find(Builders<GraphNode>.Filter.In(n => n.PageId, list)).Project(n => n.PageId).ToListAsync(ct);
        return found.ToHashSet();
    }

    // ── Write helpers ──────────────────────────────────────────────────────

    static UpdateOneModel<T> StaleUpdate<T>(string id, string reason, DateTime now) =>
        new(
            new BsonDocumentFilterDefinition<T>(new BsonDocument { { MongoFields.Id, ObjectId.Parse(id) }, { "status", nameof(EnrichmentStatus.Active) } }),
            new BsonDocumentUpdateDefinition<T>(
                new BsonDocument(
                    "$set",
                    new BsonDocument
                    {
                        { "status", nameof(EnrichmentStatus.Stale) },
                        { "staleReason", reason },
                        { "statusChangedAt", now },
                    }
                )
            )
        );

    static UpdateOneModel<T> ReactivateUpdate<T>(string id, DateTime now) =>
        new(
            new BsonDocumentFilterDefinition<T>(new BsonDocument { { MongoFields.Id, ObjectId.Parse(id) }, { "status", nameof(EnrichmentStatus.Stale) } }),
            new BsonDocumentUpdateDefinition<T>(
                new BsonDocument
                {
                    {
                        "$set",
                        new BsonDocument { { "status", nameof(EnrichmentStatus.Active) }, { "statusChangedAt", now } }
                    },
                    { "$unset", new BsonDocument("staleReason", "") },
                }
            )
        );

    static HolocronEventType StaleEventType(string reason) =>
        reason is HolocronStaleReasons.PageDeleted or HolocronStaleReasons.EndpointDeleted ? HolocronEventType.EnrichmentOrphaned : HolocronEventType.EnrichmentMarkedStale;

    /// <summary>Human-readable form of a stale reason, for event summaries and the Holocron Log.</summary>
    public static string Describe(string? reason) =>
        reason switch
        {
            HolocronStaleReasons.PageDeleted => "page deleted",
            HolocronStaleReasons.EndpointDeleted => "endpoint page deleted",
            HolocronStaleReasons.EvidenceChanged => "evidence changed",
            HolocronStaleReasons.EvidenceSourceDeleted => "evidence page deleted",
            HolocronStaleReasons.LegacyContentChanged => "page edited (old rule)",
            HolocronStaleReasons.EvidenceHolds => "evidence still holds",
            null or "" => "unknown",
            _ => reason.Replace('_', ' '),
        };

    static string PreviousReason(string? staleReason) => string.IsNullOrEmpty(staleReason) ? "" : $" (was stale: {Describe(staleReason)})";

    static void Count(Dictionary<string, int> counts, string key) => counts[key] = counts.GetValueOrDefault(key) + 1;

    static HolocronEvent NodeEvent(NodeEnrichment en, HolocronEventType type, string reason, string summary, string trigger) =>
        new()
        {
            EventType = type,
            EnrichmentId = en.Id,
            PageId = en.PageId,
            FieldPath = en.FieldPath,
            Reason = reason,
            Summary = summary,
            TriggeredBy = trigger,
            AgentVersion = HolocronAgent.AgentVersion,
        };

    static HolocronEvent EdgeEvent(EdgeEnrichment en, HolocronEventType type, string reason, string summary, string trigger) =>
        new()
        {
            EventType = type,
            EnrichmentId = en.Id,
            FromId = en.FromId,
            ToId = en.ToId,
            Label = en.Label,
            Reason = reason,
            Summary = summary,
            TriggeredBy = trigger,
            AgentVersion = HolocronAgent.AgentVersion,
        };
}

/// <summary>Result of <see cref="HolocronStalenessService.RunSweepAsync"/>. <c>MarkedStale</c> excludes orphans.</summary>
public sealed record StalenessSweepSummary(int MarkedStale, int MarkedOrphaned, int Total, bool DryRun = false, int EvidenceChanged = 0, int EvidenceSourceDeleted = 0);

/// <summary>
/// Result of <see cref="HolocronStalenessService.ReevaluateStaleAsync"/>. The <c>KeptStale</c>
/// maps count the enrichments left Stale by why: <c>evidence_changed</c>,
/// <c>evidence_source_deleted</c>, <c>unverifiable</c>, <c>orphaned</c>,
/// <c>replaced_by_newer</c>, <c>superseded</c>.
/// </summary>
public sealed record StaleReevaluationSummary(
    bool DryRun,
    int NodeStale,
    int EdgeStale,
    int NodeReactivated,
    int EdgeReactivated,
    IReadOnlyDictionary<string, int> NodeKeptStale,
    IReadOnlyDictionary<string, int> EdgeKeptStale
);
