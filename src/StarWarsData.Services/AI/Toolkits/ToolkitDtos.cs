using System.Text.Json.Serialization;

namespace StarWarsData.Services;

// Concrete DTOs returned from AI toolkit tool methods.
//
// Tool methods must NOT return JSON strings — AIFunctionFactory (Microsoft.Extensions.AI)
// auto-serializes concrete return types using web-style (camelCase) options. Returning
// pre-serialized strings breaks schema inference and makes missing/typo'd fields silent.
//
// Property names are PascalCase here and serialize to camelCase at the boundary. Optional
// members carry [JsonIgnore(WhenWritingNull)] so a tool result only spends tokens on the
// sections it actually filled — every consolidated tool returns ONE shape with optional
// parts, plus a `note` that says what self-recovery did (spec 046 FR-5).

// ===== Shared building blocks =====

public sealed record KgTemporalFacetDto(string Field, string Semantic, string Calendar, int? Year, string Text);

/// <summary>
/// Lightweight projection of an active Holocron enrichment surfaced alongside the base
/// node properties. The full evidence + reasoning live in <c>kg.enrichments</c>.
/// </summary>
public sealed record KgEnrichmentSummaryDto(string Id, string FieldPath, string Operation, string Value, string Claim, int EvidenceCount);

public sealed record GraphNodeDto(int PageId, string Name, string Type);

public sealed record GraphEdgeDto(int From, int To, string Label);

/// <summary>
/// One step of a shortest path. The same shape is the OUTPUT of <c>get_relationships(mode="path")</c>
/// and the INPUT of <c>render_path</c>, so the model can pass the steps through unchanged.
/// </summary>
public sealed record PathStepInput(int FromId, string FromName, string FromType, int ToId, string ToName, string ToType, string Label, string Evidence);

public sealed record TypeCountDto(string Type, int Count);

public sealed record LabelCountDto(string Label, int Count);

/// <summary>A node that contributed to a count bucket. Use as the building block for `references` on render tools.</summary>
public sealed record NodeRefDto(int PageId, string Title, string? WikiUrl);

/// <summary>
/// Internal batch-enrichment record. Pairs a node's wikiUrl, name, and a small property summary
/// so a single query against kg.nodes can feed citations for a list of PageIds.
/// </summary>
public sealed record NodeBatchInfoDto(string? WikiUrl, string? Name, Dictionary<string, string>? Properties);

public sealed record YearCountDto(int Year, string YearDisplay, int Count);

public sealed record NamedDegreeDto(string Name, int PageId, string Type, int Connections);

public sealed record TemporalFieldDto(string Field, string Semantic, string Calendar);

public sealed record LifecycleEventDto(string Semantic, int? Year, string Text, string Calendar);

// ===== search_entities =====

/// <summary>One ranked candidate for a name. <c>About</c> is the one-line disambiguator.</summary>
public sealed record EntityMatchDto(
    int PageId,
    string Name,
    string Type,
    string Continuity,
    string Match,
    string About,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? StartYear,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? EndYear,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? WikiUrl,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<FamilyMemberDto>? Members = null
);

/// <summary>A person belonging to a Family match — a Character a family tree can be rooted on. Most central first.</summary>
public sealed record FamilyMemberDto(int PageId, string Name, string Continuity, int KinshipLinks);

public sealed record EntityLookupDto(string Name, List<EntityMatchDto> Matches, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Note = null);

public sealed record EntitySearchResultDto(List<EntityLookupDto> Results, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Note = null);

// ===== get_entity_details =====

public sealed record EntityDetailsDto(
    int PageId,
    string Name,
    string Type,
    string Continuity,
    string Realm,
    Dictionary<string, List<string>> Properties,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? StartYear,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? EndYear,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<KgTemporalFacetDto>? Timeline,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, int>? RelationshipCounts,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? WikiUrl,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<KgEnrichmentSummaryDto>? Enrichments
);

public sealed record EntityDetailsResultDto(List<EntityDetailsDto> Entities, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Note = null);

// ===== get_relationships =====

public sealed record RelatedEntityDto(
    int PageId,
    string Name,
    string Type,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? FromYear = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ToYear = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? WikiUrl = null
);

public sealed record LineageStepDto(int Hop, int FromId, string FromName, string FromType, int ToId, string ToName, string ToType, string Label);

/// <summary>
/// The single result shape of <c>get_relationships</c>. Which optional section is filled
/// depends on <see cref="Mode"/>: <c>direct</c> → Relationships + LabelCounts, <c>lineage</c> →
/// Chain, <c>network</c> → Nodes + Edges, <c>path</c> → Connected + Path.
/// </summary>
public sealed record RelationshipsDto(
    int EntityId,
    string Mode,
    int Total,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? EntityName = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? EntityWikiUrl = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, List<RelatedEntityDto>>? Relationships = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, int>? LabelCounts = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<LineageStepDto>? Chain = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<GraphNodeDto>? Nodes = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<GraphEdgeDto>? Edges = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Connected = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<PathStepInput>? Path = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Note = null,
    // path mode with `labels` / `viaType`: false when `Path` is the unconstrained fallback.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? ConstraintMet = null
);

// ===== find_entities_by_year =====

public sealed record TimeEntityDto(
    int PageId,
    string Name,
    string Type,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Continuity = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Years = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? StartYear = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? EndYear = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] LifecycleEventDto? Event = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? WikiUrl = null
);

public sealed record TimeSearchResultDto(List<TimeEntityDto> Entities, long TotalMatches, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Note = null);

// ===== semantic_search =====

public sealed record SemanticSearchHitDto(int PageId, string Title, string? Heading, string? Type, string? Continuity, double Score, string? WikiUrl, string? SectionUrl, string Text);

public sealed record SemanticSearchResultDto(
    string Query,
    List<SemanticSearchHitDto> Results,
    int TotalResults,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Note = null
);

// ===== get_galaxy_year =====

public sealed record GalaxyFactionDto(string Faction, string Control, bool Contested);

public sealed record GalaxyRegionDto(string Region, List<GalaxyFactionDto> Factions);

public sealed record GalaxyEventDto(string Title, string? Lens, string? Place, string? Outcome, string? WikiUrl, string Continuity);

public sealed record GalaxyYearResultDto(
    int? Year,
    string? YearDisplay,
    string? Era,
    string? EraDescription,
    List<GalaxyRegionDto>? TerritoryControl,
    List<GalaxyEventDto>? EventsOnMap,
    int? TotalEvents,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Error = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<int>? NearestYears = null
);

// ===== count_entities / top_connected_entities / count_by_year_range =====

/// <summary>
/// One chart-ready bucket. <c>PageId</c>/<c>Type</c> are set when the bucket is a linked entity
/// (relationship grouping); <c>Sources</c> when it is a property value (contributing nodes for citations).
/// </summary>
public sealed record CountRowDto(
    string Label,
    int Count,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? PageId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Type = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<NodeRefDto>? Sources = null
);

/// <summary>
/// Result of <c>count_entities</c>. <c>GroupedBy</c> states what was actually aggregated
/// (property vs relationship, and the edge direction); <c>Note</c> + <c>Suggestions</c> are
/// filled when the request had to be corrected or matched nothing.
/// </summary>
public sealed record CountResultDto(
    string GroupedBy,
    List<CountRowDto> Rows,
    int Total,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Note = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<string>? Suggestions = null
);

public sealed record RankingResultDto(List<NamedDegreeDto> Rows, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Note = null);

public sealed record YearCountResultDto(
    List<YearCountDto> Rows,
    int Total,
    string CountedBy,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Note = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<string>? Suggestions = null
);

// ===== describe_schema =====

/// <summary>A relationship label as it applies to one entity type: where the edges go and how many there are.</summary>
public sealed record TypeLabelDto(
    string Label,
    int Edges,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Reverse = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Category = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? InfoboxField = null
);

public sealed record EntityTypeSchemaDto(
    string Type,
    List<string> Properties,
    List<TemporalFieldDto> DatedFields,
    List<LabelCountDto> DatedEvents,
    List<TypeLabelDto> OutgoingRelationships,
    List<TypeLabelDto> IncomingRelationships
);

/// <summary>A relationship label described from the data: meaning, reverse, and the type pairs it really connects.</summary>
public sealed record LabelInfoDto(
    string Label,
    int Edges,
    List<string> Connects,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Reverse = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Category = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Description = null
);

/// <summary>Labels linking two entity types, with the stored direction.</summary>
public sealed record TypePairLabelDto(string Label, string From, string To, int Edges);

/// <summary>
/// The single result shape of <c>describe_schema</c>; sections are filled according to the
/// arguments. With no arguments it is the overview (types, label categories, dated-event
/// vocabulary, conventions).
/// </summary>
public sealed record SchemaDto(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<TypeCountDto>? EntityTypes = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, List<string>>? LabelCategories = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<LabelCountDto>? DatedEvents = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] EntityTypeSchemaDto? EntityType = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<TypePairLabelDto>? ConnectingLabels = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<LabelInfoDto>? Labels = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<string>? TimelineCategories = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<string>? Conventions = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Note = null
);

// ===== DataExplorerToolkit (raw wiki pages — fallback) =====

public sealed record PageMatchDto(int Id, string Name, string Continuity, string WikiUrl, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<string>? MatchValue = null);

public sealed record LabelPageCountDto(string Label, int PageCount);

public sealed record ValueCountDto(string Value, int Count);

/// <summary>
/// Result of <c>search_pages</c>. On an empty match exactly one of the discovery lists is
/// filled so the next call does not have to guess: <see cref="ValidInfoboxTypes"/> when the
/// type does not exist, <see cref="AvailableLabels"/> when the field label does not, and
/// <see cref="CommonValues"/> when the label exists but the value matched nothing.
/// </summary>
public sealed record PageSearchResultDto(
    List<PageMatchDto> Pages,
    string Source,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<LabelPageCountDto>? AvailableLabels = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<string>? ValidInfoboxTypes = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<ValueCountDto>? CommonValues = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Note = null
);

public sealed record InfoboxDataRowDto(string Label, List<string> Values, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<string>? Links = null);

public sealed record PageDetailDto(
    int Id,
    string Name,
    string InfoboxType,
    string Continuity,
    string WikiUrl,
    List<InfoboxDataRowDto> Data,
    string Source,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Note = null
);
