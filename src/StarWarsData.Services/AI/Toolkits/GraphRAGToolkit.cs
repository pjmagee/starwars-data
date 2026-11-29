using System.ComponentModel;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using MongoDB.Bson;
using MongoDB.Driver;
using StarWarsData.Models;
using StarWarsData.Models.Entities;
using StarWarsData.Services.AI.RequestContext;
using StarWarsData.Services.KnowledgeGraph;
using StarWarsData.Services.KnowledgeGraph.Definitions;

namespace StarWarsData.Services;

/// <summary>
/// Knowledge-graph retrieval tools shared by the Ask agent and the Copilot (spec 046 FR-5,
/// ADR-013): resolve names, read entity facts, walk relationships, look up a time window,
/// read the galaxy-map snapshot and search article passages.
///
/// Conventions every tool here follows:
/// <list type="bullet">
///   <item>Continuity defaults from the ambient site filter via <see cref="IToolFilterContext"/>
///   (<see cref="ToolFilterContextExtensions.ResolveContinuity"/>). Only the two entity lookups
///   (<c>search_entities</c>, <c>get_entity_details</c>) may be widened past a site filter by an
///   explicit argument; every other tool is clamped to it and says so (ADR-013, amended 2026-11-28).</item>
///   <item>Tools self-recover from over-narrow arguments and say what they did in <c>note</c>.</item>
///   <item>Descriptions never mention tools another agent may not have (no render_* or raw-page
///   tools) — the same text is sent to the Copilot, which has neither.</item>
/// </list>
/// </summary>
public class GraphRAGToolkit
{
    readonly KnowledgeGraphQueryService _kg;
    readonly SemanticSearchService _search;
    readonly IMongoCollection<GalaxyYearDocument> _galaxyYears;
    readonly IMongoCollection<BsonDocument> _galaxyYearsRaw;
    readonly IToolFilterContext _filter;

    /// <summary>Continuity argument of the scoped tools: it can narrow, never leave the site filter.</summary>
    internal const string ContinuityParamDescription = "Omit: the site's continuity filter applies. Canon or Legends narrows an unfiltered site; a filtered site is never widened.";

    /// <summary>Continuity argument of the two entity lookups, which may look outside the site filter.</summary>
    internal const string LookupContinuityParamDescription = "Omit to use the site's continuity filter. Both (or the other continuity) only when the question itself is about another continuity.";
    internal const string YearParamConvention = "Year sort key: -19 = 19 BBY, 4 = 4 ABY; real-world dates use the CE year (2015).";

    const int MaxNamesPerCall = 8;
    const int MaxIdsPerCall = 20;
    const int MaxPropertyValues = 30;
    const int MaxLabelCounts = 30;

    public GraphRAGToolkit(
        KnowledgeGraphQueryService kg,
        SemanticSearchService search,
        IMongoClient mongoClient,
        string databaseName,
        IHttpContextAccessor? httpContextAccessor = null,
        IToolFilterContext? filterContext = null
    )
    {
        _kg = kg;
        _search = search;
        _filter = filterContext ?? new HttpToolFilterContext(httpContextAccessor);
        var db = mongoClient.GetDatabase(databaseName);
        _galaxyYears = db.GetCollection<GalaxyYearDocument>(Collections.GalaxyYears);
        _galaxyYearsRaw = db.GetCollection<BsonDocument>(Collections.GalaxyYears);
    }

    // ── search_entities ──────────────────────────────────────────────────

    [Description(
        """
        Resolve entity names to knowledge-graph entities. Returns ranked candidates per name, best
        first, each with pageId, type, continuity, years and a one-line `about` that tells
        same-named entities apart. Ranking: exact name, then alias, then the name without a title
        or qualifier ("Count Dooku" finds Dooku), then prefix and word matches — ties broken by how
        connected the entity is. Pass every name you need in ONE call, then use the pageIds with the
        other tools. A `note` explains any fallback (type ignored, result from another continuity).
        A Family match also lists `members` — the people to root a family tree on.
        """
    )]
    public async Task<EntitySearchResultDto> SearchEntities(
        [Description("Entity names as the user wrote them, e.g. [\"Count Dooku\", \"Jedi Order\"]. Up to 8.")] List<string> names,
        [Description("Optional entity type to prefer, e.g. Character, CelestialBody, Organization, Battle. Dropped with a note if it matches nothing.")] string? type = null,
        [Description(LookupContinuityParamDescription)] string? continuity = null,
        [Description("Candidates per name (default 5, max 10).")] int limit = 5
    )
    {
        var distinct = (names ?? []).Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxNamesPerCall).ToList();
        if (distinct.Count == 0)
            return new EntitySearchResultDto([new EntityLookupDto("", [], "No names were provided.")]);

        var scope = _filter.ResolveContinuity(continuity, ContinuityUse.Lookup);
        var realm = _filter.ResolveRealm();
        limit = Math.Clamp(limit, 1, 10);

        var resolutions = await Task.WhenAll(distinct.Select(n => _kg.ResolveEntitiesAsync(n, type, scope.Filter, realm, limit)));
        var lookups = await Task.WhenAll(resolutions.Select(r => ToLookupDtoAsync(r, scope)));

        return new EntitySearchResultDto([.. lookups], scope.PolicyNote);
    }

    /// <summary>How far down a name's candidate list a Family is still treated as "what was asked for".</summary>
    const int FamilyMemberRank = 2;
    const int MaxFamilyMembers = 8;

    async Task<EntityLookupDto> ToLookupDtoAsync(EntityResolution resolution, ContinuityScope scope)
    {
        var notes = resolution.Notes.ToList();

        // A family is not a person: the family-tree renderer is rooted on a Character, so hand
        // the model the family's people (most connected first) instead of leaving it to guess.
        List<FamilyMemberDto>? members = null;
        var family = resolution.Candidates.Take(FamilyMemberRank).FirstOrDefault(r => r.Candidate.Type.Equals(KgNodeTypes.Family, StringComparison.OrdinalIgnoreCase));
        if (family is not null)
        {
            var found = await _kg.GetFamilyMembersAsync(family.Candidate.PageId, scope.Filter ?? AsFilter(family.Candidate.Continuity), MaxFamilyMembers);
            if (found.Count > 0)
            {
                members = found.Select(m => new FamilyMemberDto(m.PageId, m.Name, m.Continuity.ToString(), m.KinshipLinks)).ToList();
                notes.Add($"'{family.Candidate.Name}' is a Family, not a person. `members` lists its people, most connected first — root a family tree on one of them.");
            }
        }

        var matches = resolution
            .Candidates.Select(r => new EntityMatchDto(
                PageId: r.Candidate.PageId,
                Name: r.Candidate.Name,
                Type: r.Candidate.Type,
                Continuity: r.Candidate.Continuity.ToString(),
                Match: EntityResolver.MatchLabel(r.Match),
                About: EntityResolver.Disambiguator(r),
                StartYear: r.Candidate.StartYear,
                EndYear: r.Candidate.EndYear,
                WikiUrl: r.Candidate.WikiUrl,
                Members: ReferenceEquals(r, family) ? members : null
            ))
            .ToList();

        if (matches.Count == 0)
            notes.Add("No entity matched. Check the spelling or try a shorter form of the name.");
        return new EntityLookupDto(resolution.Query, matches, notes.Count > 0 ? string.Join(" ", notes) : null);
    }

    static Continuity? AsFilter(Continuity continuity) => continuity is Continuity.Canon or Continuity.Legends ? continuity : null;

    // ── get_entity_details ───────────────────────────────────────────────

    [Description(
        """
        Facts about known entities by pageId — batch up to 20 ids in one call. For each entity:
        infobox `properties`; `timeline`, its dated lifecycle (semantic such as lifespan.start or
        institutional.reorganized, calendar, year, original text); and `relationshipCounts`, the
        number of edges per relationship label — these are the labels that exist for this entity.
        `enrichments` are evidence-backed additions by the Holocron agent, secondary to `properties`.
        """
    )]
    public async Task<EntityDetailsResultDto> GetEntityDetails(
        [Description("PageIds of the entities (max 20), e.g. [452890, 452893].")] List<int> entityIds,
        [Description(LookupContinuityParamDescription + " Applies to relationshipCounts only.")] string? continuity = null
    )
    {
        var ids = (entityIds ?? []).Where(id => id > 0).Distinct().Take(MaxIdsPerCall).ToList();
        if (ids.Count == 0)
            return new EntityDetailsResultDto([], "No valid pageIds were provided. Resolve names with search_entities first.");

        var scope = _filter.ResolveContinuity(continuity, ContinuityUse.Lookup);
        var nodesTask = _kg.GetEnrichedNodesAsync(ids);
        var countsTask = _kg.GetRelationshipLabelCountsAsync(ids, scope.Filter);
        await Task.WhenAll(nodesTask, countsTask);

        var byId = nodesTask.Result.ToDictionary(n => n.PageId);
        var entities = new List<EntityDetailsDto>();
        foreach (var id in ids)
        {
            if (!byId.TryGetValue(id, out var node))
                continue;
            countsTask.Result.TryGetValue(id, out var counts);
            entities.Add(
                new EntityDetailsDto(
                    PageId: node.PageId,
                    Name: node.Name,
                    Type: node.Type,
                    Continuity: node.Continuity.ToString(),
                    Realm: node.Realm.ToString(),
                    Properties: TrimProperties(node.Properties),
                    StartYear: node.StartYear,
                    EndYear: node.EndYear,
                    Timeline: node.TemporalFacets.Count > 0 ? node.TemporalFacets.OrderBy(f => f.Order).Select(ToFacetDto).ToList() : null,
                    RelationshipCounts: counts is { Count: > 0 } ? counts.OrderByDescending(kv => kv.Value).Take(MaxLabelCounts).ToDictionary(kv => kv.Key, kv => kv.Value) : null,
                    WikiUrl: node.WikiUrl,
                    Enrichments: ToEnrichmentSummaries(node.Enrichments)
                )
            );
        }

        var missing = ids.Where(id => !byId.ContainsKey(id)).ToList();
        var note = missing.Count > 0 ? $"No entity with pageId {string.Join(", ", missing)}. PageIds must come from a tool result." : null;
        return new EntityDetailsResultDto(entities, scope.WithPolicyNote(note));
    }

    static KgTemporalFacetDto ToFacetDto(TemporalFacet f) => new(f.Field, f.Semantic, f.Calendar, f.Year, f.Text);

    static Dictionary<string, List<string>> TrimProperties(Dictionary<string, List<string>>? properties)
    {
        var result = new Dictionary<string, List<string>>();
        if (properties is null)
            return result;
        foreach (var (key, values) in properties)
        {
            if (values is null || values.Count == 0)
                continue;
            var kept = values.Take(MaxPropertyValues).Select(v => Truncate(v, 300)).ToList();
            if (values.Count > MaxPropertyValues)
                kept.Add($"(+{values.Count - MaxPropertyValues} more)");
            result[key] = kept;
        }
        return result;
    }

    /// <summary>
    /// Compact projection of <see cref="NodeEnrichment"/>. Returns <c>null</c> when there are no
    /// active enrichments so empty arrays don't bloat the agent's context.
    /// </summary>
    static List<KgEnrichmentSummaryDto>? ToEnrichmentSummaries(List<NodeEnrichment>? enrichments)
    {
        if (enrichments is null || enrichments.Count == 0)
            return null;
        return enrichments
            .Select(e => new KgEnrichmentSummaryDto(
                Id: e.Id,
                FieldPath: e.FieldPath,
                Operation: e.Operation.ToString(),
                Value: e.Value.IsBsonArray ? string.Join(", ", e.Value.AsBsonArray.Select(v => v.ToString())) : e.Value.ToString() ?? string.Empty,
                Claim: e.Claim,
                EvidenceCount: e.Evidence?.Count ?? 0
            ))
            .ToList();
    }

    // ── get_relationships ────────────────────────────────────────────────

    public const string ModeDirect = "direct";
    public const string ModeLineage = "lineage";
    public const string ModeNetwork = "network";
    public const string ModePath = "path";

    [Description(
        """
        Relationships of one entity, read from that entity's side (an inbound edge is returned
        under its reverse label, e.g. apprentices appear as master_of). Modes:
          direct  (default) neighbours grouped by label, plus `labelCounts` for every label the
                  entity has. Narrow with `labels` or one `category`.
          lineage follow ONE label hop by hop: labels=["apprentice_of"] gives the chain of
                  masters, ["master_of"] the apprentices, ["child_of"] ancestors, ["followed_by"]
                  what came next.
          network every entity within maxDepth hops (1–3), optionally only via `labels`.
          path    the shortest connection to `targetEntityId` (up to 4 hops) as ordered steps;
                  `labels` / `viaType` constrain it (viaType="Character": through people only).
        If a filter matches nothing, the tool returns what the entity does have and says so in `note`.
        """
    )]
    public async Task<RelationshipsDto> GetRelationships(
        [Description("PageId of the entity.")] int entityId,
        [Description("direct, lineage, network or path. Default direct.")] string mode = ModeDirect,
        [Description("Relationship labels to keep, e.g. [\"parent_of\", \"sibling_of\"]. Forward or reverse form. Lineage mode uses the first.")] List<string>? labels = null,
        [Description("direct mode: one label category instead of labels — family, mentorship, military, political, location, biological, …")] string? category = null,
        [Description("path mode: pageId of the entity to connect to.")] int? targetEntityId = null,
        [Description("lineage: hops to follow (default 5, max 10). network: 1–3 (default 2). path: max path length (default 3, max 4).")] int? maxDepth = null,
        [Description("network/path: only edges active from this year on. " + YearParamConvention)] int? yearFrom = null,
        [Description("network/path: only edges active up to this year.")] int? yearTo = null,
        [Description(ContinuityParamDescription)] string? continuity = null,
        [Description("direct mode: max neighbours returned (default 40, max 100).")] int limit = 40,
        [Description("path mode: every step must connect two entities of this type, e.g. Character.")] string? viaType = null
    )
    {
        var scope = _filter.ResolveContinuity(continuity);
        var cleanLabels = MongoSafe.SanitizeAll(labels).Select(l => l.Trim()).Where(l => l.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        var result = (mode ?? ModeDirect).Trim().ToLowerInvariant() switch
        {
            ModeLineage => await LineageAsync(entityId, cleanLabels, maxDepth ?? 5, scope),
            ModeNetwork => await NetworkAsync(entityId, cleanLabels, maxDepth ?? 2, yearFrom, yearTo, scope),
            ModePath => await PathAsync(entityId, targetEntityId, maxDepth ?? 3, yearFrom, yearTo, cleanLabels, viaType, scope),
            _ => await DirectAsync(entityId, cleanLabels, category, limit, scope),
        };
        return scope.PolicyNote is null ? result : result with { Note = scope.WithPolicyNote(result.Note) };
    }

    async Task<RelationshipsDto> DirectAsync(int entityId, List<string> labels, string? category, int limit, ContinuityScope scope)
    {
        var notes = new List<string>();
        limit = Math.Clamp(limit, 1, 100);

        if (!string.IsNullOrWhiteSpace(category))
        {
            var categoryLabels = LabelsInCategory(category);
            if (categoryLabels.Count == 0)
                notes.Add($"'{category}' is not a relationship category (valid: {string.Join(", ", Categories())}); category ignored.");
            else
                labels = labels.Concat(categoryLabels).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        var filter = labels.Count > 0 ? string.Join(",", labels) : null;
        var edgesTask = _kg.GetAllEdgesForEntityAsync(entityId, filter, scope.Arg, limit);
        var countsTask = _kg.GetRelationshipLabelCountsAsync([entityId], scope.Filter);
        await Task.WhenAll(edgesTask, countsTask);
        var edges = edgesTask.Result;
        countsTask.Result.TryGetValue(entityId, out var labelCounts);

        // Self-recovery 1: an over-narrow label/category filter. Return the unfiltered neighbours.
        if (edges.Count == 0 && filter is not null && labelCounts is { Count: > 0 })
        {
            edges = await _kg.GetAllEdgesForEntityAsync(entityId, null, scope.Arg, limit);
            notes.Add($"No relationship matched the filter ({Describe(labels, category)}); returned all relationships instead. `labelCounts` lists the labels this entity has.");
        }

        // Self-recovery 2: nothing in the active continuity. Broaden, and say so.
        if (edges.Count == 0 && scope.Filter is not null)
        {
            var broadCounts = await _kg.GetRelationshipLabelCountsAsync([entityId], null);
            if (broadCounts.TryGetValue(entityId, out var all) && all.Count > 0)
            {
                edges = await _kg.GetAllEdgesForEntityAsync(entityId, null, null, limit);
                labelCounts = all;
                notes.Add($"This entity has no {scope.Filter} relationships; these are from other continuities — say so if you use them.");
            }
        }

        if (edges.Count == 0)
        {
            notes.Add("No relationships found for this pageId.");
            return new RelationshipsDto(entityId, ModeDirect, 0, Note: string.Join(" ", notes));
        }

        // One batched node read gives every neighbour (and the root) a citable wikiUrl.
        var ids = edges.Select(e => e.ToId).Append(entityId).Distinct().ToList();
        var info = await _kg.GetNodePropertiesBatchAsync(ids);
        info.TryGetValue(entityId, out var root);

        var grouped = edges
            .GroupBy(e => e.Label)
            .ToDictionary(
                g => g.Key,
                g =>
                    g.Select(e =>
                        {
                            info.TryGetValue(e.ToId, out var target);
                            return new RelatedEntityDto(e.ToId, e.ToName, e.ToType, e.FromYear, e.ToYear, target?.WikiUrl);
                        })
                        .ToList()
            );

        var total = labelCounts?.Values.Sum() ?? edges.Count;
        if (total > edges.Count && filter is null)
            notes.Add($"Showing {edges.Count} of {total} relationships (strongest first). Filter by `labels` to see the rest of a label.");

        return new RelationshipsDto(
            EntityId: entityId,
            Mode: ModeDirect,
            Total: edges.Count,
            EntityName: root?.Name ?? edges[0].FromName,
            EntityWikiUrl: root?.WikiUrl,
            Relationships: grouped,
            LabelCounts: labelCounts is { Count: > 0 } ? labelCounts.OrderByDescending(kv => kv.Value).Take(MaxLabelCounts).ToDictionary(kv => kv.Key, kv => kv.Value) : null,
            Note: notes.Count > 0 ? string.Join(" ", notes) : null
        );
    }

    async Task<RelationshipsDto> LineageAsync(int entityId, List<string> labels, int maxDepth, ContinuityScope scope)
    {
        if (labels.Count == 0)
            return await LabelHintAsync(entityId, ModeLineage, scope, "Lineage mode needs one label to follow, e.g. labels=[\"apprentice_of\"].");

        var label = labels[0];
        maxDepth = Math.Clamp(maxDepth, 1, 10);

        // "label" is read from the entity's side: entity —label→ next —label→ … The edges may be
        // stored that way (walk forward) or as the reverse relationship pointing back at the
        // entity (walk the reverse-named label against its stored direction).
        var result = await _kg.GetLineageAsync(entityId, label, "forward", maxDepth, scope.Arg);
        var storedAs = label;
        var reversed = false;
        if (result.Chain.Count == 0)
        {
            foreach (var variant in KnowledgeGraphQueryService.LabelVariants(label).Where(v => !v.Equals(label, StringComparison.OrdinalIgnoreCase)))
            {
                var attempt = await _kg.GetLineageAsync(entityId, variant, "reverse", maxDepth, scope.Arg);
                if (attempt.Chain.Count == 0)
                    continue;
                result = attempt;
                storedAs = variant;
                reversed = true;
                break;
            }
        }

        if (result.Chain.Count == 0)
            return await LabelHintAsync(entityId, ModeLineage, scope, $"No '{label}' chain starts at this entity.", result.RootName);

        var chain = result
            .Chain.Select(s =>
                reversed
                    ? new LineageStepDto(s.Hop, s.ToId, s.ToName, s.ToType, s.FromId, s.FromName, s.FromType, label)
                    : new LineageStepDto(s.Hop, s.FromId, s.FromName, s.FromType, s.ToId, s.ToName, s.ToType, label)
            )
            .ToList();

        return new RelationshipsDto(
            EntityId: entityId,
            Mode: ModeLineage,
            Total: chain.Count,
            EntityName: result.RootName,
            Chain: chain,
            Note: reversed ? $"Followed '{label}' using the stored '{storedAs}' edges. Each step reads from → {label} → to." : null
        );
    }

    async Task<RelationshipsDto> NetworkAsync(int entityId, List<string> labels, int maxDepth, int? yearFrom, int? yearTo, ContinuityScope scope)
    {
        maxDepth = Math.Clamp(maxDepth, 1, 3);
        var filter = labels.Count > 0 ? string.Join(",", labels) : null;
        var graph = await _kg.QueryGraphAsync(entityId, filter, maxDepth, scope.Arg, yearFrom: yearFrom, yearTo: yearTo, ct: default);

        string? note = null;
        if (graph.Edges.Count == 0 && filter is not null)
        {
            graph = await _kg.QueryGraphAsync(entityId, null, maxDepth, scope.Arg, yearFrom: yearFrom, yearTo: yearTo, ct: default);
            if (graph.Edges.Count > 0)
                note = $"No edges with labels [{string.Join(", ", labels)}]; returned the unfiltered network instead.";
        }

        if (graph.Edges.Count == 0)
            return await LabelHintAsync(entityId, ModeNetwork, scope, "No connected entities found.", graph.RootName);

        if (graph.Truncated)
            note = (note is null ? "" : note + " ") + "Network truncated at the node cap; narrow with `labels` or a lower maxDepth.";

        return new RelationshipsDto(
            EntityId: entityId,
            Mode: ModeNetwork,
            Total: graph.Edges.Count,
            EntityName: graph.RootName,
            Nodes: graph.Nodes.Select(n => new GraphNodeDto(n.Id, n.Name, n.Type)).ToList(),
            Edges: graph.Edges.Select(e => new GraphEdgeDto(e.FromId, e.ToId, e.Label)).ToList(),
            Note: note
        );
    }

    async Task<RelationshipsDto> PathAsync(int entityId, int? targetEntityId, int maxHops, int? yearFrom, int? yearTo, List<string> labels, string? viaType, ContinuityScope scope)
    {
        if (targetEntityId is not { } target)
            return new RelationshipsDto(entityId, ModePath, 0, Connected: false, Note: "Path mode needs targetEntityId — the pageId of the entity to connect to.");
        if (target == entityId)
            return new RelationshipsDto(entityId, ModePath, 0, Connected: true, Path: [], Note: "Both ids are the same entity.");

        maxHops = Math.Clamp(maxHops, 1, 4);
        var notes = new List<string>();

        string? nodeType = null;
        if (!string.IsNullOrWhiteSpace(viaType))
        {
            var (canonical, typeNote, _) = await _kg.ResolveTypeNameAsync(viaType);
            if (canonical is null)
                notes.Add($"{typeNote} viaType ignored.");
            else
                nodeType = canonical;
        }
        IReadOnlyCollection<string>? pathLabels = labels.Count > 0 ? labels : null;
        var constrained = pathLabels is not null || nodeType is not null;
        var constraint = string.Join(
            " and ",
            new[] { nodeType is null ? null : $"only {nodeType}-to-{nodeType} steps", pathLabels is null ? null : $"only the labels [{string.Join(", ", pathLabels)}]" }.Where(c => c is not null)
        );

        var (connected, path) = await _kg.FindConnectionsAsync(entityId, target, maxHops, scope.Arg, yearFrom, yearTo, pathLabels, nodeType);

        // Self-recovery: a temporal window can hide the only path (the constraint is kept).
        if (!connected && (yearFrom is not null || yearTo is not null))
        {
            (connected, path) = await _kg.FindConnectionsAsync(entityId, target, maxHops, scope.Arg, null, null, pathLabels, nodeType);
            if (connected)
                notes.Add("No path inside the requested years; this path ignores the year window.");
        }

        // A constraint that cannot be met is NOT silently dropped: say so, and return the
        // unconstrained path marked as such so the answer can show what does connect them.
        if (!connected && constrained)
        {
            (connected, path) = await _kg.FindConnectionsAsync(entityId, target, maxHops, scope.Arg, null, null);
            if (!connected)
                return new RelationshipsDto(entityId, ModePath, 0, Connected: false, Note: Join(notes, $"No connection within {maxHops} hops, with or without the constraint ({constraint})."));

            var through = path.Skip(1).Select(s => $"{s.fromName} ({s.fromType})").Distinct().ToList();
            notes.Add(
                $"No path within {maxHops} hops satisfies the constraint ({constraint}). `path` is the shortest UNCONSTRAINED connection"
                    + (through.Count > 0 ? $", which passes through {string.Join(", ", through)}" : "")
                    + " — if you show it, say plainly that it does not meet the constraint."
            );
            return new RelationshipsDto(EntityId: entityId, Mode: ModePath, Total: path.Count, Connected: true, Path: path.Select(ToPathStep).ToList(), ConstraintMet: false, Note: Join(notes));
        }

        if (!connected && scope.Filter is not null)
        {
            (connected, path) = await _kg.FindConnectionsAsync(entityId, target, maxHops, null, null, null);
            if (connected)
                notes.Add($"No {scope.Filter}-only path; this path crosses other continuities — say so if you use it.");
        }

        if (!connected)
            return new RelationshipsDto(entityId, ModePath, 0, Connected: false, Note: Join(notes, $"No connection within {maxHops} hops."));

        return new RelationshipsDto(
            EntityId: entityId,
            Mode: ModePath,
            Total: path.Count,
            Connected: true,
            Path: path.Select(ToPathStep).ToList(),
            ConstraintMet: constrained ? true : null,
            Note: Join(notes)
        );
    }

    static PathStepInput ToPathStep((int from, int to, string label, string evidence, string fromName, string fromType, string toName, string toType) s) =>
        new(s.from, s.fromName, s.fromType, s.to, s.toName, s.toType, s.label, Truncate(s.evidence, 160));

    static string? Join(List<string> notes, string? extra = null)
    {
        var all = extra is null ? notes : [.. notes, extra];
        return all.Count == 0 ? null : string.Join(" ", all);
    }

    /// <summary>Empty-result helper: return the labels the entity actually has so the next call is not a guess.</summary>
    async Task<RelationshipsDto> LabelHintAsync(int entityId, string mode, ContinuityScope scope, string message, string? entityName = null)
    {
        var counts = await _kg.GetRelationshipLabelCountsAsync([entityId], scope.Filter);
        counts.TryGetValue(entityId, out var labelCounts);
        var hint = labelCounts is { Count: > 0 } ? " `labelCounts` lists the labels this entity has." : " This entity has no relationships in the knowledge graph.";
        return new RelationshipsDto(
            EntityId: entityId,
            Mode: mode,
            Total: 0,
            EntityName: entityName,
            LabelCounts: labelCounts is { Count: > 0 } ? labelCounts.OrderByDescending(kv => kv.Value).Take(MaxLabelCounts).ToDictionary(kv => kv.Key, kv => kv.Value) : null,
            Note: message + hint
        );
    }

    static string Describe(List<string> labels, string? category) => string.IsNullOrWhiteSpace(category) ? string.Join(", ", labels) : $"category {category}";

    internal static List<string> Categories() =>
        FieldSemantics
            .Relationships.Values.Select(d => d.Category)
            .Where(c => !string.IsNullOrEmpty(c))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(c => c, StringComparer.OrdinalIgnoreCase)
            .ToList();

    internal static List<string> LabelsInCategory(string category)
    {
        var labels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in FieldSemantics.Relationships.Values)
        {
            if (!string.Equals(d.Category, category.Trim(), StringComparison.OrdinalIgnoreCase))
                continue;
            labels.Add(d.Label);
            if (!string.IsNullOrEmpty(d.Reverse))
                labels.Add(d.Reverse);
        }
        return [.. labels];
    }

    // ── find_entities_by_year ────────────────────────────────────────────

    [Description(
        """
        List entities active in a year or year range, most-connected first, with the total number
        of matches. `semantic` says what the date means:
          a dimension — lifespan (alive), conflict (being fought), institutional (in existence),
          construction, creation, publication (released), usage;
          or one lifecycle event as dimension.role — lifespan.end, conflict.start,
          institutional.reorganized, publication.release … — which returns the dated event itself.
        Omit `semantic` to match on overall start/end years. A filter that matches nothing is
        retried more broadly and `note` says how.
        E.g. alive in 19 BBY: year=-19, type=Character, semantic=lifespan · books published in
        2015: year=2015, type=Book, semantic=publication.
        """
    )]
    public async Task<TimeSearchResultDto> FindEntitiesByYear(
        [Description("Year, or start of the range. " + YearParamConvention)] int year,
        [Description("Entity type, e.g. Character, Government, Battle, War, Book. Omit for all types.")] string? type = null,
        [Description("End of the range. Omit for a single year.")] int? yearEnd = null,
        [Description("Dimension (lifespan, conflict, institutional, construction, creation, publication, usage) or dimension.role (e.g. institutional.reorganized).")] string? semantic = null,
        [Description(ContinuityParamDescription)] string? continuity = null,
        [Description("Max results (default 20, max 50).")] int limit = 20
    )
    {
        var scope = _filter.ResolveContinuity(continuity);
        var realm = _filter.ResolveRealm();
        var start = Math.Min(year, yearEnd ?? year);
        var end = Math.Max(year, yearEnd ?? year);
        limit = Math.Clamp(limit, 1, 50);
        semantic = string.IsNullOrWhiteSpace(semantic) ? null : MongoSafe.Sanitize(semantic).Trim().ToLowerInvariant();
        var notes = new List<string>();

        if (!string.IsNullOrWhiteSpace(type))
        {
            var (canonical, typeNote, closest) = await _kg.ResolveTypeNameAsync(type);
            if (canonical is null)
                return new TimeSearchResultDto([], 0, typeNote + (closest.Count == 0 ? " describe_schema lists the valid types." : ""));
            if (typeNote is not null)
                notes.Add(typeNote);
            type = canonical;
        }
        else
        {
            type = null;
        }

        // A dimension.role asks for one dated lifecycle event: return the event itself.
        if (semantic is not null && semantic.Contains('.'))
        {
            var events = await _kg.FindByLifecycleTransitionAsync(semantic, start, end, type, scope.Arg, limit);
            if (events.Count > 0)
            {
                var rows = events.Select(e => new TimeEntityDto(e.pageId, e.name, e.type, Event: new LifecycleEventDto(e.semantic, e.year, e.text, e.calendar))).ToList();
                return new TimeSearchResultDto(rows, rows.Count, scope.WithPolicyNote(rows.Count == limit ? $"Showing the first {limit} by year; more may exist." : null));
            }

            var recorded = await _kg.GetTemporalSemanticsAsync(type, scope.Filter);
            var dimension = semantic[..semantic.IndexOf('.')];
            notes.Add(
                recorded.Count == 0
                    ? $"No dated events are recorded for {type ?? "these entities"}{ContinuitySuffix(scope)}."
                    : $"No '{semantic}' event in that range{ContinuitySuffix(scope)}. Events recorded for {type ?? "all types"}: {string.Join(", ", recorded.Take(12).Select(r => $"{r.semantic} ({r.count})"))}. Retried on the '{dimension}' dimension."
            );
            semantic = dimension;
        }

        var emptyExplained = false;
        var (entities, total) = await _kg.FindEntitiesByTimeAsync(type, start, end, semantic, scope.Filter, realm, limit);

        // Self-recovery 1: many entities have start/end years but no facet tagged with the
        // requested dimension. Fall back to the plain start/end envelope.
        if (total == 0 && semantic is not null)
        {
            (entities, total) = await _kg.FindEntitiesByTimeAsync(type, start, end, null, scope.Filter, realm, limit);
            if (total > 0)
                notes.Add($"Nothing carries a '{semantic}' date in that range; matched on overall start/end years instead.");
        }

        // Self-recovery 2: out-of-universe media has no Canon/Legends tag. Admit unclassified
        // entries — never the opposite continuity — and say so.
        if (total == 0 && scope.Filter is not null)
        {
            (entities, total) = await _kg.FindEntitiesByTimeAsync(type, start, end, semantic, scope.Filter, realm, limit, includeUnclassified: true);
            if (total > 0)
            {
                notes.Add($"Nothing tagged {scope.Filter}; included entries with no continuity tag (out-of-universe media).");
            }
            else
            {
                var (_, anyContinuity) = await _kg.FindEntitiesByTimeAsync(type, start, end, null, null, realm, 1);
                if (anyContinuity > 0)
                {
                    notes.Add(
                        scope.SiteFiltered
                            ? $"0 matches in {scope.Filter}; {anyContinuity} exist in other continuities, which the site filter excludes — say that, do not list them."
                            : $"0 matches in {scope.Filter}; {anyContinuity} exist across all continuities (omit continuity to include them and label them as such)."
                    );
                    emptyExplained = true;
                }
            }
        }

        if (total == 0 && !emptyExplained)
            notes.Add($"No {type ?? "entity"} matched that year range{ContinuitySuffix(scope)}.");
        else if (total > entities.Count)
            notes.Add($"Showing the {entities.Count} most-connected of {total} matches.");

        var result = entities
            .Select(c => new TimeEntityDto(c.PageId, c.Name, c.Type, c.Continuity.ToString(), EntityResolver.FormatYears(c.StartYear, c.EndYear, c.Realm), c.StartYear, c.EndYear, WikiUrl: c.WikiUrl))
            .ToList();
        return new TimeSearchResultDto(result, total, scope.WithPolicyNote(notes.Count > 0 ? string.Join(" ", notes) : null));
    }

    static string ContinuitySuffix(ContinuityScope scope) => scope.Filter is { } c ? $" in {c}" : "";

    // ── semantic_search ──────────────────────────────────────────────────

    [Description(
        """
        Search wiki article passages by meaning. Use for why / how / motivation / aftermath / lore
        questions that structured facts cannot answer. Returns passages with title, pageId, wikiUrl
        and a section link. One broad query covers a topic — rewording the same question returns
        the same passages.
        """
    )]
    public async Task<SemanticSearchResultDto> SemanticSearch(
        [Description("Natural-language query, e.g. \"aftermath of the Battle of Endor\".")] string query,
        [Description("Optional entity type of the source article, e.g. Character, Battle.")] string? type = null,
        [Description(ContinuityParamDescription)] string? continuity = null,
        [Description("Max passages (default 5, max 10).")] int limit = 5
    )
    {
        limit = Math.Clamp(limit, 1, 10);
        var scope = _filter.ResolveContinuity(continuity);
        var realm = _filter.ResolveRealm();
        var types = !string.IsNullOrWhiteSpace(type) ? new[] { type.Trim() } : null;

        var results = await _search.SearchAsync(query, types, scope.Filter, realm, limit: limit);
        string? note = null;

        // Self-recovery: a type filter is the usual cause of an empty passage search.
        if (results.Count == 0 && types is not null)
        {
            results = await _search.SearchAsync(query, null, scope.Filter, realm, limit: limit);
            if (results.Count > 0)
                note = $"No passages from {type} articles; searched all article types instead.";
        }

        if (results.Count == 0)
            return new SemanticSearchResultDto(query, [], 0, scope.WithPolicyNote($"No matching passages{ContinuitySuffix(scope)}."));

        return new SemanticSearchResultDto(
            Query: query,
            Results: results
                .Select(r => new SemanticSearchHitDto(
                    PageId: r.PageId,
                    Title: r.Title,
                    Heading: r.Heading,
                    Type: r.Type,
                    Continuity: r.Continuity,
                    Score: Math.Round(r.Score, 4),
                    WikiUrl: r.WikiUrl,
                    SectionUrl: r.SectionUrl,
                    Text: Truncate(r.Text, 1500)
                ))
                .ToList(),
            TotalResults: results.Count,
            Note: scope.WithPolicyNote(note)
        );
    }

    // ── get_galaxy_year ──────────────────────────────────────────────────

    [Description(
        """
        Galaxy-map snapshot for one year: era, territory control by region, and the events placed
        on the map (already limited to the site's continuity). If there is no snapshot for the
        year, returns the nearest years that have one.
        """
    )]
    public async Task<GalaxyYearResultDto> GetGalaxyYear([Description(YearParamConvention)] int year)
    {
        var doc = await _galaxyYears.Find(d => d.Year == year).FirstOrDefaultAsync();
        if (doc is null)
        {
            var nearest = await _galaxyYearsRaw.Find(Builders<BsonDocument>.Filter.Ne(MongoFields.Id, "overview")).SortBy(d => d[MongoFields.Id]).ToListAsync();
            var available = nearest.Select(d => d[MongoFields.Id].AsInt32).OrderBy(y => Math.Abs(y - year)).Take(5).ToList();
            return new GalaxyYearResultDto(null, null, null, null, null, null, null, Error: $"No data for year {year}.", NearestYears: available);
        }

        // Honour the request-scoped continuity filter: with Canon selected the agent never
        // sees Legends events and so cannot mention them (ADR-008).
        var continuityFilter = _filter.ResolveContinuity(null).Filter;
        var filteredEvents = doc.EventCells.SelectMany(c => c.Events).Where(e => PassesContinuity(e.Continuity, continuityFilter)).Take(30).ToList();
        var filteredTotal =
            doc.EventCells.Sum(c => c.Events.Count(e => PassesContinuity(e.Continuity, continuityFilter))) + (doc.UnresolvedEvents?.Count(e => PassesContinuity(e.Continuity, continuityFilter)) ?? 0);

        return new GalaxyYearResultDto(
            Year: doc.Year,
            YearDisplay: doc.YearDisplay,
            Era: doc.Era,
            EraDescription: doc.EraDescription,
            TerritoryControl: doc.Regions.Select(r => new GalaxyRegionDto(
                    Region: r.Region,
                    Factions: r.Factions.Select(f => new GalaxyFactionDto(f.Faction, $"{f.Control * 100:0}%", f.Contested)).ToList()
                ))
                .ToList(),
            EventsOnMap: filteredEvents.Select(e => new GalaxyEventDto(e.Title, e.Lens, e.Place, e.Outcome, e.WikiUrl, e.Continuity.ToString())).ToList(),
            TotalEvents: filteredTotal
        );
    }

    /// <summary>A galaxy-map event passes when no filter is active, it matches the filter, or it belongs to both continuities.</summary>
    internal static bool PassesContinuity(Continuity eventContinuity, Continuity? filter) => filter is null || eventContinuity == filter.Value || eventContinuity == Continuity.Both;

    public IReadOnlyList<AITool> AsAIFunctions(JsonSerializerOptions serializerOptions)
    {
        return
        [
            ToolArgumentCoercion.Create(SearchEntities, ToolNames.GraphRAG.SearchEntities, serializerOptions),
            ToolArgumentCoercion.Create(GetEntityDetails, ToolNames.GraphRAG.GetEntityDetails, serializerOptions),
            ToolArgumentCoercion.Create(GetRelationships, ToolNames.GraphRAG.GetRelationships, serializerOptions),
            ToolArgumentCoercion.Create(FindEntitiesByYear, ToolNames.GraphRAG.FindEntitiesByYear, serializerOptions),
            ToolArgumentCoercion.Create(GetGalaxyYear, ToolNames.GraphRAG.GetGalaxyYear, serializerOptions),
            ToolArgumentCoercion.Create(SemanticSearch, ToolNames.GraphRAG.SemanticSearch, serializerOptions),
        ];
    }

    static string Truncate(string? s, int max) =>
        string.IsNullOrEmpty(s) ? ""
        : s.Length > max ? s[..(max - 1)] + "…"
        : s;
}
