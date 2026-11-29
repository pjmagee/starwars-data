using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;
using MongoDB.Bson;
using MongoDB.Driver;
using StarWarsData.Models;
using StarWarsData.Services.AI.RequestContext;
using StarWarsData.Services.KnowledgeGraph.Ontology;

namespace StarWarsData.Services;

/// <summary>
/// Spec 048 research prototype: <c>follow_path</c>, a typed multi-hop traversal planned against
/// the generated ontology. One call walks a relation path ("homeworld → in_system") from up to ten
/// entities at once — the shape that today takes one <c>get_relationships</c> call per entity per
/// hop. Each hop is resolved through the ontology (stored label, reverse label or synonym) and
/// checked against its domain before any query runs; a hop that cannot start from the current
/// types is refused with the relations that can.
///
/// Registered only when <see cref="SettingsOptions.AgentOntologyMode"/> includes <c>Paths</c>.
/// Continuity follows the site filter like every other scoped tool (ADR-013).
/// </summary>
public sealed class OntologyToolkit(KgOntologyProvider ontology, IMongoClient mongoClient, string databaseName, IToolFilterContext? filterContext = null)
{
    const int MaxStarts = 10;
    const int MaxHops = 4;
    const int MaxEdgesPerHop = 2000;

    readonly IMongoDatabase _db = mongoClient.GetDatabase(databaseName);
    readonly IToolFilterContext _filter = filterContext ?? FixedToolFilterContext.None;

    [Description(
        """
        Follow a chain of relationships from one or more entities in ONE call, e.g. the systems of
        several characters' homeworlds: entityIds=[a,b], path=["homeworld","in_system"]; who trained
        an entity's apprentices: path=["apprentices","apprentice_of"]. Each hop is a relationship
        label, its reverse, or a plain phrase ("trained", "parents", "ruled by"). Every hop is
        checked against the schema; if one cannot start from the entities reached so far, the result
        says which relationships can. Returns, per starting entity, every entity reached with its
        hop and the entity it was reached from.
        """
    )]
    public async Task<FollowPathDto> FollowPath(
        [Description("PageIds to start from (1–10).")] List<int> entityIds,
        [Description("Relationship hops in order (1–4).")] List<string> path,
        [Description("Only relationships active from this year on (undated ones are kept). " + GraphRAGToolkit.YearParamConvention)] int? yearFrom = null,
        [Description("Only relationships active up to this year (undated ones are kept).")] int? yearTo = null,
        [Description(GraphRAGToolkit.ContinuityParamDescription)] string? continuity = null,
        [Description("Max entities reached per entity per hop (default 15, max 40).")] int limit = 15
    )
    {
        var scope = _filter.ResolveContinuity(continuity);
        var o = await ontology.GetAsync();
        var ids = (entityIds ?? []).Distinct().Take(MaxStarts).ToList();
        var hops = (path ?? []).Select(MongoSafe.Sanitize).Select(h => h.Trim()).Where(h => h.Length > 0).Take(MaxHops).ToList();
        limit = Math.Clamp(limit, 1, 40);
        var notes = new List<string>();
        if (ids.Count == 0 || hops.Count == 0)
            return new FollowPathDto([], [], scope.WithPolicyNote("Pass at least one entityId and one hop."));
        if ((entityIds?.Count ?? 0) > MaxStarts || (path?.Count ?? 0) > MaxHops)
            notes.Add($"Only the first {MaxStarts} entities and {MaxHops} hops were used.");

        var startDocs = await _db.GetCollection<BsonDocument>(Collections.KgNodes)
            .Find(new BsonDocument("_id", new BsonDocument("$in", new BsonArray(ids))))
            .Project(new BsonDocument { { "name", 1 }, { "type", 1 } })
            .ToListAsync();
        var starts = startDocs.Select(d => new PathNodeDto(d["_id"].ToInt32(), d.GetValue("name", "").ToString()!, d.GetValue("type", "").ToString()!, 0, null, null)).ToList();
        var missing = ids.Except(starts.Select(s => s.PageId)).ToList();
        if (missing.Count > 0)
            notes.Add($"Not in the knowledge graph: {string.Join(", ", missing)}.");

        // Per start: everything reached so far, and the current frontier.
        var reached = starts.ToDictionary(s => s.PageId, _ => new List<PathNodeDto>());
        var frontier = starts.ToDictionary(s => s.PageId, s => new List<PathNodeDto> { s });
        var plan = new List<PathHopDto>();

        for (var h = 0; h < hops.Count; h++)
        {
            var current = frontier.Values.SelectMany(f => f).ToList();
            if (current.Count == 0)
                break;
            var currentTypes = current.Select(n => n.Type).Where(t => t.Length > 0).Distinct().ToList();

            if (o.ResolveRelation(hops[h]) is not { } resolved)
            {
                notes.Add($"Hop {h + 1} \"{hops[h]}\" is not a relationship in the schema. From {string.Join("/", currentTypes)} you can follow: {Suggest(o, currentTypes)}.");
                break;
            }
            var (rel, inverse) = resolved;
            var spelling = inverse ? rel.Inverse ?? rel.Label : rel.Label;
            if (!CanStartFrom(o, rel, inverse, currentTypes))
            {
                var source = string.Join("/", KgOntology.SourceTypes(rel, inverse).Take(4).Select(t => t.Type));
                notes.Add(
                    $"Hop {h + 1} \"{hops[h]}\" ({spelling}) starts from {source}, not from {string.Join("/", currentTypes)}; it was not run. From {string.Join("/", currentTypes)} you can follow: {Suggest(o, currentTypes)}."
                );
                break;
            }
            plan.Add(new PathHopDto(h + 1, hops[h], spelling, string.Join("/", KgOntology.TargetTypes(rel, inverse).Take(4).Select(t => t.Type))));

            var byFrom = await StepAsync(rel, inverse, current.Select(n => n.PageId).Distinct().ToList(), scope, yearFrom, yearTo);
            var next = new Dictionary<int, List<PathNodeDto>>();
            var hopTotal = 0;
            foreach (var (startId, nodes) in frontier)
            {
                var seen = reached[startId].Select(n => n.PageId).Append(startId).ToHashSet();
                var list = new List<PathNodeDto>();
                foreach (var node in nodes)
                foreach (var step in byFrom.GetValueOrDefault(node.PageId, []).Take(limit))
                    if (seen.Add(step.PageId))
                        list.Add(step with { Hop = h + 1, Via = node.PageId });
                reached[startId].AddRange(list);
                next[startId] = list;
                hopTotal += list.Count;
            }
            if (hopTotal == 0)
                notes.Add($"Hop {h + 1} ({spelling}) found nothing{scope.FilterHint}");
            frontier = next;
        }

        var results = starts.Select(s => new PathResultDto(s.PageId, s.Name, s.Type, reached[s.PageId])).ToList();
        return new FollowPathDto(plan, results, scope.WithPolicyNote(notes.Count > 0 ? string.Join(" ", notes) : null));
    }

    /// <summary>
    /// True when the hop's source side (domain going forward, range going backwards) shares a type
    /// — or failing that an abstract class — with the entities reached so far.
    /// </summary>
    internal static bool CanStartFrom(KgOntology o, OntologyRelation rel, bool inverse, IReadOnlyCollection<string> types)
    {
        var source = KgOntology.SourceTypes(rel, inverse).Select(t => t.Type).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (types.Any(source.Contains))
            return true;
        var sourceClasses = source.Select(t => o.Class(t)?.Parent).Where(p => p is not null && p != OntologyCuration.Root).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return types.Any(t => o.Class(t)?.Parent is { } p && sourceClasses.Contains(p));
    }

    static string Suggest(KgOntology o, IReadOnlyCollection<string> types) => string.Join(", ", o.RelationsFrom(types, 10).Select(r => r.Spelling).Distinct());

    async Task<Dictionary<int, List<PathNodeDto>>> StepAsync(OntologyRelation rel, bool inverse, List<int> from, ContinuityScope scope, int? yearFrom, int? yearTo)
    {
        var edges = _db.GetCollection<BsonDocument>(Collections.KgEdges);
        var ids = new BsonArray(from);

        // Walking "forward" means: from the edge's source to its target under rel.Label, or from
        // the target to the source under the stored inverse spelling (both directions are stored
        // for some labels, e.g. apprentice_of / master_of). Symmetric labels are walked both ways.
        var clauses = new BsonArray();
        void Add(string idField, string label) => clauses.Add(new BsonDocument { { idField, new BsonDocument("$in", ids) }, { "label", label } });
        var forwardLabel = inverse ? rel.Inverse : rel.Label;
        var backwardLabel = inverse ? rel.Label : rel.Inverse;
        if (!string.IsNullOrEmpty(forwardLabel))
            Add("fromId", forwardLabel);
        if (!string.IsNullOrEmpty(backwardLabel))
            Add("toId", backwardLabel);
        if (rel.Symmetric)
            Add("toId", rel.Label);

        var filter = new BsonDocument("$or", clauses);
        if (scope.Filter is { } c)
            filter["continuity"] = c.ToString();
        if (yearTo is { } yt)
            filter["$and"] = new BsonArray { new BsonDocument("$or", new BsonArray { new BsonDocument("fromYear", BsonNull.Value), new BsonDocument("fromYear", new BsonDocument("$lte", yt)) }) };
        if (yearFrom is { } yf)
        {
            var clause = new BsonDocument("$or", new BsonArray { new BsonDocument("toYear", BsonNull.Value), new BsonDocument("toYear", new BsonDocument("$gte", yf)) });
            if (filter.Contains("$and"))
                filter["$and"].AsBsonArray.Add(clause);
            else
                filter["$and"] = new BsonArray { clause };
        }

        var docs = await edges
            .Find(filter)
            .Project(
                new BsonDocument
                {
                    { "fromId", 1 },
                    { "fromName", 1 },
                    { "fromType", 1 },
                    { "toId", 1 },
                    { "toName", 1 },
                    { "toType", 1 },
                    { "label", 1 },
                    { "fromYear", 1 },
                    { "toYear", 1 },
                    { "weight", 1 },
                }
            )
            .Sort(new BsonDocument("weight", -1))
            .Limit(MaxEdgesPerHop)
            .ToListAsync();

        var fromSet = from.ToHashSet();
        var result = new Dictionary<int, List<PathNodeDto>>();
        foreach (var d in docs)
        {
            var fromId = d["fromId"].ToInt32();
            var toId = d["toId"].ToInt32();
            var label = d["label"].AsString;
            // Orientation: which end is the frontier node for this edge?
            var leavesFromSource =
                fromSet.Contains(fromId) && (label.Equals(forwardLabel, StringComparison.OrdinalIgnoreCase) || (rel.Symmetric && label.Equals(rel.Label, StringComparison.OrdinalIgnoreCase)));
            var (here, there, name, type) = leavesFromSource
                ? (fromId, toId, d.GetValue("toName", "").ToString()!, d.GetValue("toType", "").ToString()!)
                : (toId, fromId, d.GetValue("fromName", "").ToString()!, d.GetValue("fromType", "").ToString()!);
            if (!fromSet.Contains(here))
                continue;
            int? Year(string k) => d.TryGetValue(k, out var v) && v.IsNumeric ? v.ToInt32() : null;
            var years = (Year("fromYear"), Year("toYear")) switch
            {
                (null, null) => null,
                var (a, b) => $"{a?.ToString() ?? "?"}..{b?.ToString() ?? "?"}",
            };
            if (!result.TryGetValue(here, out var list))
                result[here] = list = [];
            if (list.All(n => n.PageId != there))
                list.Add(new PathNodeDto(there, name, type, 0, null, years));
        }
        return result;
    }

    public IReadOnlyList<AITool> AsAIFunctions(JsonSerializerOptions serializerOptions) => [ToolArgumentCoercion.Create(FollowPath, ToolNames.Ontology.FollowPath, serializerOptions)];
}

/// <summary>One hop as planned: what was asked, the stored spelling walked, the types it leads to.</summary>
public sealed record PathHopDto(int Hop, string Asked, string Label, string To);

/// <summary>An entity reached by <c>follow_path</c>; <c>Via</c> is the pageId it was reached from.</summary>
public sealed record PathNodeDto(
    int PageId,
    string Name,
    string Type,
    int Hop,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Via,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Years
);

/// <summary>Per starting entity: everything reached, in hop order (<c>matches</c> is the row list the empty-result check reads).</summary>
public sealed record PathResultDto(int PageId, string Name, string Type, [property: JsonPropertyName("matches")] List<PathNodeDto> Matches);

public sealed record FollowPathDto(List<PathHopDto> Plan, List<PathResultDto> Results, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Note);
