using System.Collections.Concurrent;
using System.ComponentModel;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using MongoDB.Driver;
using StarWarsData.Models;
using StarWarsData.Models.Entities;
using StarWarsData.Services.AI.RequestContext;
using StarWarsData.Services.KnowledgeGraph.Definitions;

namespace StarWarsData.Services;

/// <summary>
/// Knowledge-graph aggregation and discovery tools shared by the Ask agent and the Copilot
/// (spec 046 FR-5, ADR-013). Four tools replace the previous sixteen:
/// <c>count_entities</c> (group a type by a property or a relationship),
/// <c>top_connected_entities</c> (rank by edge count), <c>count_by_year_range</c>
/// (time series) and <c>describe_schema</c> (types, labels, dated events — read from the data).
///
/// Every count comes from a real MongoDB aggregation, never from the model. Continuity
/// defaults from the ambient site filter (<see cref="IToolFilterContext"/>) and is clamped to
/// it: with Canon selected on the site no argument can make a count include Legends (ADR-013,
/// amended 2026-11-28) — an ignored argument is reported in <c>note</c>. Aggregations are
/// never silently widened to another continuity either — an empty result explains why and
/// lists what does exist instead.
/// </summary>
public partial class KGAnalyticsToolkit
{
    readonly KnowledgeGraphQueryService _kg;
    readonly IMongoDatabase _database;
    readonly IToolFilterContext _filter;
    readonly bool _includeTimelineCategories;
    readonly ConcurrentDictionary<string, (DateTime At, SchemaDto Value)> _overviewCache = new();

    const string ContinuityParamDescription = GraphRAGToolkit.ContinuityParamDescription;
    const string GroupByType = "type";
    const int MaxBuckets = 200;
    static readonly TimeSpan OverviewCacheLifetime = TimeSpan.FromHours(6);

    [GeneratedRegex(@"^[a-z]+(\.[a-z]+)?$")]
    private static partial Regex SemanticPattern();

    /// <param name="includeTimelineCategories">
    /// True for the Ask agent only: adds the timeline category names to the schema overview
    /// (they are an input of its timeline renderer; meaningless to the Copilot).
    /// </param>
    public KGAnalyticsToolkit(KnowledgeGraphQueryService kg, IMongoClient mongoClient, string databaseName, IToolFilterContext? filterContext = null, bool includeTimelineCategories = false)
    {
        _kg = kg;
        _database = mongoClient.GetDatabase(databaseName);
        _filter = filterContext ?? FixedToolFilterContext.None;
        _includeTimelineCategories = includeTimelineCategories;
    }

    static string YearDisplay(int year) =>
        year < 0 ? $"{Math.Abs(year)} BBY"
        : year == 0 ? "0 BBY/ABY"
        : $"{year} ABY";

    /// <summary>
    /// Sentence appended to an empty result: which filter applied, and (truthfully) whether an
    /// argument could change it. It must not read as "stop": the same result lists what does
    /// exist, and a corrected call is the right next step. (An earlier wording ended "say so
    /// instead of retrying", and the model then gave up on a chart it could have drawn.)
    /// </summary>
    static string ContinuitySuffix(ContinuityScope scope) =>
        scope.Filter is not { } c ? ""
        : scope.SiteFiltered ? $" Counted within {c} only: the {c} continuity filter was applied (site setting) and no argument widens it."
        : $" The {c} continuity filter was applied (your argument); omit continuity to count every continuity.";

    /// <summary>
    /// Canonical type name, or an error message when the name matches nothing. A synonym that
    /// was mapped ("Planet" → CelestialBody) is reported through <paramref name="notes"/>.
    /// </summary>
    async Task<(string? Canonical, string? Error)> ResolveTypeAsync(string? type, List<string>? notes = null)
    {
        if (string.IsNullOrWhiteSpace(type))
            return (null, null);
        var (canonical, note, closest) = await _kg.ResolveTypeNameAsync(type);
        if (canonical is null)
            return (null, note + (closest.Count == 0 ? " Call describe_schema with no arguments for the list of types." : ""));
        if (note is not null)
            notes?.Add(note);
        return (canonical, null);
    }

    // ── count_entities ───────────────────────────────────────────────────

    [Description(
        """
        Count entities of a type grouped by one dimension — chart-ready rows from the knowledge
        graph. `groupBy` is an infobox property (Gender, Alignment, Era, Outcome), a relationship
        (species, homeworld, affiliated_with, part_of_conflict — rows are then the linked entities), or
        "type" for the overall type distribution. The tool works out whether the field is stored
        as a property or as a relationship and which way the edges run; `groupedBy` reports it.
        To count only the entities connected to one entity, add scopeEntityId + scopeLabel
        (species of Jedi Order members: entityType=Character, groupBy=species,
        scopeEntityId=<Jedi Order pageId>, scopeLabel=member_of).
        An empty result lists the properties and relationship labels that do exist.
        """
    )]
    public async Task<CountResultDto> CountEntities(
        [Description("Property name, relationship label, or \"type\".")] string groupBy,
        [Description("Entity type being counted, e.g. Character, Battle, ForcePower. Required unless groupBy is \"type\" or a scope is given.")] string? entityType = null,
        [Description("Optional: count only entities linked to this pageId.")] int? scopeEntityId = null,
        [Description("Relationship linking the counted entities to scopeEntityId, e.g. member_of, affiliated_with, fought_in. Either direction.")] string? scopeLabel = null,
        [Description("Relationship grouping only: keep rows whose linked entity is of this type, e.g. Organization.")] string? linkedType = null,
        [Description("Max rows (default 20, max 50).")] int limit = 20,
        [Description("Property grouping only: example entities returned per row for citations (default 3, max 10).")] int maxSources = 3,
        [Description(ContinuityParamDescription)] string? continuity = null
    )
    {
        var scope = _filter.ResolveContinuity(continuity);
        var result = await CountEntitiesAsync(groupBy, entityType, scopeEntityId, scopeLabel, linkedType, limit, maxSources, scope);
        return scope.PolicyNote is null ? result : result with { Note = scope.WithPolicyNote(result.Note) };
    }

    async Task<CountResultDto> CountEntitiesAsync(string groupBy, string? entityType, int? scopeEntityId, string? scopeLabel, string? linkedType, int limit, int maxSources, ContinuityScope scope)
    {
        limit = Math.Clamp(limit, 1, 50);
        maxSources = Math.Clamp(maxSources, 1, 10);
        groupBy = MongoSafe.Sanitize(groupBy).Trim();
        var notes = new List<string>();

        if (groupBy.Length == 0)
            return new CountResultDto("nothing", [], 0, "groupBy is required: a property name, a relationship label, or \"type\".");

        if (groupBy.Equals(GroupByType, StringComparison.OrdinalIgnoreCase) && scopeEntityId is null)
        {
            var types = await _kg.CountNodesByTypeAsync(scope.Arg, limit);
            return new CountResultDto(
                "entity type",
                types.Select(t => new CountRowDto(t.type, t.count)).ToList(),
                types.Sum(t => t.count),
                types.Count == 0 ? "No entities." + ContinuitySuffix(scope) : null
            );
        }

        var (type, typeError) = await ResolveTypeAsync(entityType, notes);
        if (typeError is not null)
            return new CountResultDto("nothing", [], 0, typeError);

        // Optional scope: only entities linked to one root entity.
        IReadOnlyCollection<int>? scopedIds = null;
        if (scopeEntityId is { } rootId)
        {
            if (string.IsNullOrWhiteSpace(scopeLabel))
                return await ScopeHintAsync(rootId, scope, "scopeLabel is required with scopeEntityId — the relationship that links the counted entities to it.");

            var ids = await _kg.GetLinkedEntityIdsAsync(rootId, scopeLabel, type, scope.Filter);
            if (ids.Count == 0 && type is not null)
            {
                ids = await _kg.GetLinkedEntityIdsAsync(rootId, scopeLabel, null, scope.Filter);
                if (ids.Count > 0)
                {
                    notes.Add($"No {type} is linked by '{scopeLabel}'; counted the linked entities of every type instead.");
                    type = null;
                }
            }
            if (ids.Count == 0)
                return await ScopeHintAsync(rootId, scope, $"No entity is linked to pageId {rootId} by '{scopeLabel}'.");
            scopedIds = ids;
        }
        else if (type is null)
        {
            return new CountResultDto("nothing", [], 0, "entityType is required (or pass scopeEntityId + scopeLabel, or groupBy=\"type\").");
        }

        // Decide property vs relationship. An infobox field that links to other pages
        // ("Species", "Homeworld", "Affiliation(s)") is stored as edges, not as a property.
        string? relationshipLabel = null;
        if (FieldSemantics.Relationships.TryGetValue(groupBy, out var fieldDefinition))
        {
            relationshipLabel = fieldDefinition.Label;
            if (!fieldDefinition.Label.Equals(groupBy, StringComparison.OrdinalIgnoreCase))
                notes.Add($"'{groupBy}' is stored as the relationship '{fieldDefinition.Label}'.");
        }
        else if (IsKnownLabel(groupBy))
        {
            relationshipLabel = groupBy;
        }

        var scopeText = scopedIds is null ? "" : $" linked to pageId {scopeEntityId} by '{scopeLabel}'";
        var subject = type ?? "entities";

        if (relationshipLabel is not null)
        {
            var byRelationship = await CountRelationshipAsync(subject, type, scopedIds, relationshipLabel, linkedType, scope, limit, scopeText);
            if (byRelationship is not null)
                return byRelationship with { Note = Join(notes, byRelationship.Note) };

            // Not edges after all — fall through to the property with the same name.
            notes.Add($"No '{relationshipLabel}' edges found for {subject}{scopeText}; tried it as a property.");
        }

        var property = CanonicalProperty(type, groupBy);
        if (KnowledgeGraphQueryService.IsSafePropertyName(property))
        {
            var buckets = scopedIds is null
                ? await _kg.CountNodesByPropertyAsync(type!, property, scope.Arg, limit, maxSources)
                : await _kg.CountPropertyForNodesAsync(scopedIds, property, type, limit, maxSources);
            if (buckets.Count > 0)
            {
                var rows = buckets.Select(b => new CountRowDto(b.value, b.count, Sources: b.sources.Count > 0 ? b.sources : null)).ToList();
                return new CountResultDto($"property '{property}' of {subject}{scopeText}", rows, rows.Sum(r => r.Count), Join(notes));
            }
        }

        // The property is empty: the name may be a relationship label the registry does not know.
        if (relationshipLabel is null)
        {
            var slug = groupBy.ToLowerInvariant().Replace(' ', '_');
            var byRelationship = await CountRelationshipAsync(subject, type, scopedIds, slug, linkedType, scope, limit, scopeText);
            if (byRelationship is not null)
                return byRelationship with { Note = Join(notes, byRelationship.Note) };
        }

        // Nothing matched: say what the type does have so the next call is not a guess.
        var suggestions = new List<string>();
        if (type is not null)
        {
            var labels = await _kg.GetEdgeLabelsForSourceTypeAsync(type, scope.Arg);
            if (labels.Count > 0)
                suggestions.Add("relationships: " + string.Join(", ", labels.Take(12).Select(l => $"{l.label} ({l.count})")));
            var properties = InfoboxDefinitionRegistry
                .ForTemplate(type)
                .Properties.Where(p => !p.Equals("Titles", StringComparison.OrdinalIgnoreCase))
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .Take(20)
                .ToList();
            if (properties.Count > 0)
                suggestions.Add("properties: " + string.Join(", ", properties));
        }

        notes.Add(
            $"No {subject}{scopeText} has '{groupBy}' as a property or relationship. `suggestions` lists what it does have — group by one of those, or by time with count_by_year_range."
                + ContinuitySuffix(scope)
        );
        return new CountResultDto("nothing", [], 0, Join(notes), suggestions.Count > 0 ? suggestions : null);
    }

    async Task<CountResultDto?> CountRelationshipAsync(
        string subject,
        string? type,
        IReadOnlyCollection<int>? scopedIds,
        string label,
        string? linkedType,
        ContinuityScope scope,
        int limit,
        string scopeText
    )
    {
        var result = await _kg.CountByRelationshipAsync(type, scopedIds, label, linkedType, scope.Filter, limit);
        string? note = null;

        // Self-recovery: an over-narrow linkedType is the usual reason a known label counts nothing.
        if (result.Rows.Count == 0 && !string.IsNullOrWhiteSpace(linkedType))
        {
            result = await _kg.CountByRelationshipAsync(type, scopedIds, label, null, scope.Filter, limit);
            if (result.Rows.Count > 0)
                note = $"No '{label}' edge reaches a {linkedType}; dropped linkedType. Rows carry the linked entity's actual type.";
        }

        if (result.Rows.Count == 0)
            return null;

        var rows = result.Rows.Select(r => new CountRowDto(r.Name, r.Count, r.PageId, r.Type)).ToList();
        var shape =
            result.CountedSide == KnowledgeGraphQueryService.EdgeSide.From
                ? $"{subject}{scopeText} grouped by the entity they point to via '{result.Label}'"
                : $"{subject}{scopeText} grouped by the entity that points to them via '{result.Label}'";
        return new CountResultDto(shape, rows, rows.Sum(r => r.Count), note);
    }

    /// <summary>A scope that matched nothing: return the labels the root entity actually has.</summary>
    async Task<CountResultDto> ScopeHintAsync(int rootId, ContinuityScope scope, string message)
    {
        var counts = await _kg.GetRelationshipLabelCountsAsync([rootId], scope.Filter);
        var suggestions =
            counts.TryGetValue(rootId, out var labels) && labels.Count > 0
                ? new List<string> { "labels on this entity: " + string.Join(", ", labels.OrderByDescending(kv => kv.Value).Take(15).Select(kv => $"{kv.Key} ({kv.Value})")) }
                : null;
        return new CountResultDto(
            "nothing",
            [],
            0,
            message + (suggestions is null ? " The entity has no relationships." + ContinuitySuffix(scope) : " Use one of its labels as scopeLabel."),
            suggestions
        );
    }

    static bool IsKnownLabel(string value) =>
        KnowledgeGraphQueryService.LabelVariants(value).Count > 1 || FieldSemantics.Relationships.Values.Any(d => d.Label.Equals(value, StringComparison.OrdinalIgnoreCase)) || value.Contains('_');

    /// <summary>Fix the casing of a property name against the type's infobox schema ("gender" → "Gender").</summary>
    static string CanonicalProperty(string? type, string property)
    {
        if (type is not null && InfoboxDefinitionRegistry.ForTemplate(type).Properties.TryGetValue(property, out var declared))
            return declared;
        return FieldSemantics.Properties.FirstOrDefault(p => p.Equals(property, StringComparison.OrdinalIgnoreCase)) ?? property;
    }

    static string? Join(List<string> notes, string? extra = null)
    {
        var all = extra is null ? notes : [.. notes, extra];
        return all.Count == 0 ? null : string.Join(" ", all);
    }

    // ── top_connected_entities ───────────────────────────────────────────

    [Description(
        """
        Rank individual entities by how many relationships they have (both directions). Optionally
        only entities of one type and/or only one relationship label — e.g. most connected
        characters; wars with the most battles (entityType=War, label=part_of_conflict).
        """
    )]
    public async Task<RankingResultDto> TopConnectedEntities(
        [Description("Entity type to rank, e.g. Character. Omit for all types.")] string? entityType = null,
        [Description("Relationship label to count, e.g. part_of_conflict. Omit for all relationships.")] string? label = null,
        [Description("Max rows (default 20, max 50).")] int limit = 20,
        [Description(ContinuityParamDescription)] string? continuity = null
    )
    {
        var scope = _filter.ResolveContinuity(continuity);
        var notes = new List<string>();
        var (type, typeError) = await ResolveTypeAsync(entityType, notes);
        if (typeError is not null)
            return new RankingResultDto([], typeError);

        var ranked = await _kg.RankEntitiesByEdgesAsync(type, label, scope.Filter, limit);
        if (ranked.Count > 0)
            return new RankingResultDto(ranked.Select(r => new NamedDegreeDto(r.name, r.id, r.type, r.degree)).ToList(), scope.WithPolicyNote(Join(notes)));

        if (!string.IsNullOrWhiteSpace(label) && type is not null)
        {
            var outgoing = await _kg.GetEdgeLabelsForSourceTypeAsync(type, scope.Arg);
            var incoming = await _kg.GetEdgeLabelsForTargetTypeAsync(type, scope.Filter);
            var known = outgoing.Concat(incoming).GroupBy(l => l.label).Select(g => (label: g.Key, count: g.Sum(x => x.count))).OrderByDescending(l => l.count).Take(15).ToList();
            return new RankingResultDto(
                [],
                scope.WithPolicyNote($"No '{label}' edge touches a {type}. Labels on {type}: {string.Join(", ", known.Select(l => $"{l.label} ({l.count})"))}." + ContinuitySuffix(scope))
            );
        }

        return new RankingResultDto([], scope.WithPolicyNote("No relationships matched." + ContinuitySuffix(scope)));
    }

    // ── count_by_year_range ──────────────────────────────────────────────

    [Description(
        """
        Count entities per year bucket for time-series charts. Without `semantic`, buckets by each
        entity's start year. With a lifecycle event — lifespan.end (deaths), lifespan.start
        (births), conflict.start, institutional.reorganized, publication.release … — buckets by
        that dated event, and entityType becomes optional. An empty result lists the events that
        exist for the type.
        """
    )]
    public async Task<YearCountResultDto> CountByYearRange(
        [Description("Start of the range. " + GraphRAGToolkit.YearParamConvention)] int startYear,
        [Description("End of the range.")] int endYear,
        [Description("Entity type, e.g. Battle, Character, Book. Required unless `semantic` is a full dimension.role.")] string? entityType = null,
        [Description("Dated event to count: dimension.role (lifespan.end) or a dimension (publication).")] string? semantic = null,
        [Description("Years per bucket: 1, 10, 100, … (default 1).")] int bucket = 1,
        [Description(ContinuityParamDescription)] string? continuity = null
    )
    {
        var scope = _filter.ResolveContinuity(continuity);
        var start = Math.Min(startYear, endYear);
        var end = Math.Max(startYear, endYear);
        bucket = Math.Max(bucket, 1);
        var notes = new List<string>();

        var (type, typeError) = await ResolveTypeAsync(entityType, notes);
        if (typeError is not null)
            return new YearCountResultDto([], 0, "nothing", typeError);

        semantic = string.IsNullOrWhiteSpace(semantic) ? null : semantic.Trim().ToLowerInvariant();
        if (semantic is not null && !SemanticPattern().IsMatch(semantic))
            return new YearCountResultDto([], 0, "nothing", $"'{semantic}' is not a dated-event name. Use dimension.role such as lifespan.end, conflict.start or publication.release.");

        // Keep the series chartable: widen the bucket instead of returning thousands of rows.
        if ((long)(end - start) / bucket > MaxBuckets)
        {
            var widened = (int)Math.Ceiling((end - start) / (double)MaxBuckets);
            notes.Add($"Bucket widened from {bucket} to {widened} years to keep the series under {MaxBuckets} points.");
            bucket = widened;
        }

        List<(int year, int count)> buckets;
        string countedBy;
        if (semantic is not null && semantic.Contains('.'))
        {
            buckets = await _kg.CountLifecycleTransitionsAsync(semantic, start, end, bucket, type, scope.Arg);
            countedBy = $"'{semantic}' events of {type ?? "all types"}";
        }
        else if (type is null)
        {
            return new YearCountResultDto([], 0, "nothing", "entityType is required unless `semantic` is a full dimension.role such as lifespan.end.");
        }
        else
        {
            buckets = await _kg.CountByYearRangeAsync(type, start, end, bucket, scope.Arg, semantic);
            countedBy = semantic is null ? $"start year of {type}" : $"'{semantic}.*' events of {type}";
        }

        var rows = buckets.Select(b => new YearCountDto(b.year, YearDisplay(b.year), b.count)).ToList();
        if (rows.Count > 0)
            return new YearCountResultDto(rows, rows.Sum(r => r.Count), countedBy, scope.WithPolicyNote(Join(notes)));

        var recorded = await _kg.GetTemporalSemanticsAsync(type, scope.Filter);
        notes.Add($"Nothing counted by {countedBy} between {YearDisplay(start)} and {YearDisplay(end)}." + ContinuitySuffix(scope));
        return new YearCountResultDto(
            [],
            0,
            countedBy,
            scope.WithPolicyNote(Join(notes)),
            recorded.Count > 0 ? [$"events recorded for {type ?? "all types"}: " + string.Join(", ", recorded.Take(15).Select(r => $"{r.semantic} ({r.count})"))] : null
        );
    }

    // ── describe_schema ──────────────────────────────────────────────────

    [Description(
        """
        What the knowledge graph contains — call it when unsure of a type, property or relationship
        name instead of guessing.
          no arguments            entity types with counts, relationship labels by category, the
                                  dated-event vocabulary and the year/continuity conventions
          entityType              its properties, dated fields and events, and the relationship
                                  labels actually present to and from it, with edge counts
          entityType + relatedType the labels that connect the two types, with direction
          labels                  meaning, reverse label and the type pairs each label connects
          category                the labels in one category (family, military, political, …)
        """
    )]
    public async Task<SchemaDto> DescribeSchema(
        [Description("Entity type to describe, e.g. Battle.")] string? entityType = null,
        [Description("Second type: list the labels connecting entityType and relatedType.")] string? relatedType = null,
        [Description("Relationship labels to explain, e.g. [\"member_of\", \"affiliated_with\"].")] List<string>? labels = null,
        [Description("Label category to list, e.g. family.")] string? category = null,
        [Description(ContinuityParamDescription)] string? continuity = null
    )
    {
        var scope = _filter.ResolveContinuity(continuity);
        var cleanLabels = MongoSafe.SanitizeAll(labels).Select(l => l.Trim()).Where(l => l.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Take(12).ToList();
        var notes = new List<string>();

        var nothingRequested = string.IsNullOrWhiteSpace(entityType) && cleanLabels.Count == 0 && string.IsNullOrWhiteSpace(category);
        if (nothingRequested)
        {
            // The overview is cached per continuity; the policy note belongs to this call only.
            var overview = await OverviewAsync(scope);
            return scope.PolicyNote is null ? overview : overview with { Note = scope.WithPolicyNote(overview.Note) };
        }

        EntityTypeSchemaDto? typeSchema = null;
        List<TypePairLabelDto>? connecting = null;
        if (!string.IsNullOrWhiteSpace(entityType))
        {
            var (type, typeError) = await ResolveTypeAsync(entityType, notes);
            if (type is null)
            {
                notes.Add(typeError!);
            }
            else if (!string.IsNullOrWhiteSpace(relatedType))
            {
                var (related, relatedError) = await ResolveTypeAsync(relatedType, notes);
                if (related is null)
                {
                    notes.Add(relatedError!);
                }
                else
                {
                    var forward = await _kg.CountEdgesBetweenTypesAsync(type, related, scope.Arg, 15);
                    var backward = type.Equals(related, StringComparison.Ordinal) ? [] : await _kg.CountEdgesBetweenTypesAsync(related, type, scope.Arg, 15);
                    connecting = forward
                        .Select(l => new TypePairLabelDto(l.label, type, related, l.count))
                        .Concat(backward.Select(l => new TypePairLabelDto(l.label, related, type, l.count)))
                        .OrderByDescending(l => l.Edges)
                        .ToList();
                    if (connecting.Count == 0)
                        notes.Add($"No edges connect {type} and {related} directly." + ContinuitySuffix(scope));
                }
            }
            else
            {
                typeSchema = await DescribeTypeAsync(type, scope);
            }
        }

        Dictionary<string, List<string>>? categories = null;
        if (!string.IsNullOrWhiteSpace(category))
        {
            var inCategory = FieldSemantics
                .Relationships.Values.Where(d => string.Equals(d.Category, category.Trim(), StringComparison.OrdinalIgnoreCase))
                .Select(d => d.Label)
                .Distinct()
                .OrderBy(l => l)
                .ToList();
            if (inCategory.Count == 0)
                notes.Add($"'{category}' is not a label category. Categories: {string.Join(", ", GraphRAGToolkit.Categories())}.");
            else
                categories = new Dictionary<string, List<string>> { [category.Trim().ToLowerInvariant()] = inCategory };
        }

        var labelInfo = cleanLabels.Count > 0 ? await DescribeLabelsAsync(cleanLabels, scope, notes) : null;

        return new SchemaDto(
            LabelCategories: categories,
            EntityType: typeSchema,
            ConnectingLabels: connecting,
            Labels: labelInfo,
            Note: scope.WithPolicyNote(notes.Count > 0 ? string.Join(" ", notes) : null)
        );
    }

    async Task<EntityTypeSchemaDto> DescribeTypeAsync(string type, ContinuityScope scope)
    {
        var definition = InfoboxDefinitionRegistry.ForTemplate(type);
        var fieldByLabel = definition.Relationships.GroupBy(kv => kv.Value.Label, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().Key, StringComparer.OrdinalIgnoreCase);

        var outgoingTask = _kg.GetEdgeLabelsForSourceTypeAsync(type, scope.Arg);
        var incomingTask = _kg.GetEdgeLabelsForTargetTypeAsync(type, scope.Filter);
        var eventsTask = _kg.GetTemporalSemanticsAsync(type, scope.Filter);
        await Task.WhenAll(outgoingTask, incomingTask, eventsTask);

        TypeLabelDto Describe((string label, int count) l, bool outgoing)
        {
            var known = FieldSemantics.Relationships.Values.FirstOrDefault(d => d.Label.Equals(l.label, StringComparison.OrdinalIgnoreCase));
            return new TypeLabelDto(
                l.label,
                l.count,
                Reverse: string.IsNullOrEmpty(known?.Reverse) ? null : known!.Reverse,
                Category: string.IsNullOrEmpty(known?.Category) ? null : known!.Category,
                InfoboxField: outgoing && fieldByLabel.TryGetValue(l.label, out var field) ? field : null
            );
        }

        return new EntityTypeSchemaDto(
            Type: type,
            Properties: definition.Properties.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList(),
            DatedFields: definition.TemporalFields.Select(kv => new TemporalFieldDto(kv.Key, kv.Value.Semantic, kv.Value.Calendar)).OrderBy(x => x.Field, StringComparer.OrdinalIgnoreCase).ToList(),
            DatedEvents: eventsTask.Result.Select(e => new LabelCountDto(e.semantic, e.count)).ToList(),
            OutgoingRelationships: outgoingTask.Result.Take(25).Select(l => Describe(l, outgoing: true)).ToList(),
            IncomingRelationships: incomingTask.Result.Take(15).Select(l => Describe(l, outgoing: false)).ToList()
        );
    }

    async Task<List<LabelInfoDto>> DescribeLabelsAsync(List<string> labels, ContinuityScope scope, List<string> notes)
    {
        // Ask for every spelling so a reverse-form label ("master_of") still finds its edges.
        var spellings = labels.SelectMany(KnowledgeGraphQueryService.LabelVariants).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var pairs = await _kg.GetLabelTypePairsAsync(spellings, scope.Filter);
        var result = new List<LabelInfoDto>();

        foreach (var label in labels)
        {
            var known = FieldSemantics.Relationships.Values.FirstOrDefault(d => d.Label.Equals(label, StringComparison.OrdinalIgnoreCase));
            var asReverseOf = FieldSemantics.Relationships.Values.FirstOrDefault(d => d.Reverse.Equals(label, StringComparison.OrdinalIgnoreCase));
            var own = pairs.Where(p => p.label.Equals(label, StringComparison.OrdinalIgnoreCase)).ToList();

            var connects = own.Select(p => $"{p.fromType} → {p.toType} ({p.count})").ToList();
            var edges = own.Sum(p => p.count);
            string? description = string.IsNullOrEmpty(known?.Description) ? null : known!.Description;

            if (own.Count == 0 && asReverseOf is not null)
            {
                // Stored under the forward label; read its pairs backwards.
                var forward = pairs.Where(p => p.label.Equals(asReverseOf.Label, StringComparison.OrdinalIgnoreCase)).ToList();
                connects = forward.Select(p => $"{p.toType} → {p.fromType} ({p.count})").ToList();
                edges = forward.Sum(p => p.count);
                description = $"Reverse reading of '{asReverseOf.Label}' edges.";
            }

            if (edges == 0)
                notes.Add($"'{label}' has no edges{(scope.Filter is { } c ? $" in {c}" : "")}.");

            result.Add(
                new LabelInfoDto(
                    label,
                    edges,
                    connects,
                    Reverse: known is not null && !string.IsNullOrEmpty(known.Reverse) ? known.Reverse : asReverseOf?.Label,
                    Category: known?.Category ?? asReverseOf?.Category,
                    Description: description
                )
            );
        }

        return result;
    }

    async Task<SchemaDto> OverviewAsync(ContinuityScope scope)
    {
        var key = scope.Arg ?? "all";
        if (_overviewCache.TryGetValue(key, out var cached) && DateTime.UtcNow - cached.At < OverviewCacheLifetime)
            return cached.Value;

        var typesTask = _kg.CountNodesByTypeAsync(scope.Arg, 50);
        var eventsTask = _kg.GetTemporalSemanticsAsync(null, scope.Filter);
        await Task.WhenAll(typesTask, eventsTask);

        var categories = FieldSemantics
            .Relationships.Values.Where(d => !string.IsNullOrEmpty(d.Category))
            .GroupBy(d => d.Category, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Select(d => d.Label).Distinct().OrderBy(l => l).ToList());

        List<string>? timelineCategories = null;
        if (_includeTimelineCategories)
        {
            var names = await (await _database.ListCollectionNamesAsync()).ToListAsync();
            timelineCategories = names
                .Where(n => n.StartsWith(Collections.TimelinePrefix, StringComparison.Ordinal))
                .Select(n => n[Collections.TimelinePrefix.Length..])
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        var overview = new SchemaDto(
            EntityTypes: typesTask.Result.Select(t => new TypeCountDto(t.type, t.count)).ToList(),
            LabelCategories: categories,
            DatedEvents: eventsTask.Result.Select(e => new LabelCountDto(e.semantic, e.count)).ToList(),
            TimelineCategories: timelineCategories,
            Conventions:
            [
                "Years are sort keys: negative = BBY, positive = ABY (-19 = 19 BBY). Real-world dates (publications, real people) use CE years (2015).",
                "A dated event is dimension.role, e.g. lifespan.start/end, conflict.start/end/point, institutional.start/end/reorganized, publication.release.",
                "Relationship labels are read from the entity's side; an inbound edge appears under its reverse label.",
                "The site's continuity filter (Canon or Legends) applies to every tool. Counts, lists and graphs never leave it; only an entity lookup may look in another continuity when the question asks for one.",
                "Entity types shown are the 50 most common; any type name returned by a tool is valid.",
            ],
            Note: scope.Filter is { } c ? $"Counts are for {c}." : null
        );

        _overviewCache[key] = (DateTime.UtcNow, overview);
        return overview;
    }

    public IReadOnlyList<AITool> AsAIFunctions(JsonSerializerOptions serializerOptions)
    {
        return
        [
            ToolArgumentCoercion.Create(CountEntities, ToolNames.KGAnalytics.CountEntities, serializerOptions),
            ToolArgumentCoercion.Create(TopConnectedEntities, ToolNames.KGAnalytics.TopConnectedEntities, serializerOptions),
            ToolArgumentCoercion.Create(CountByYearRange, ToolNames.KGAnalytics.CountByYearRange, serializerOptions),
            ToolArgumentCoercion.Create(DescribeSchema, ToolNames.KGAnalytics.DescribeSchema, serializerOptions),
        ];
    }
}
