namespace StarWarsData.Services;

/// <summary>
/// Canonical tool names registered by the AI toolkits.
///
/// Single source of truth — every <c>AIFunctionFactory.Create(..., name)</c> call in
/// the Services project and every test assertion that references a tool name should
/// use one of these constants instead of a string literal. Renaming a tool then
/// becomes a single edit picked up by the compiler everywhere.
///
/// Grouped by toolkit so the calling site stays self-documenting (e.g.
/// <c>ToolNames.GraphRAG.SearchEntities</c>).
/// </summary>
public static class ToolNames
{
    /// <summary><see cref="ComponentToolkit"/> — UI render descriptors.</summary>
    public static class Component
    {
        public const string RenderTable = "render_table";
        public const string RenderDataTable = "render_data_table";
        public const string RenderChart = "render_chart";
        public const string RenderGraph = "render_graph";
        public const string RenderPath = "render_path";
        public const string RenderFamilyTree = "render_family_tree";
        public const string RenderTimeline = "render_timeline";
        public const string RenderInfobox = "render_infobox";
        public const string RenderMarkdown = "render_markdown";
        public const string RenderAurebesh = "render_aurebesh";
    }

    /// <summary>
    /// <see cref="GraphRAGToolkit"/> — knowledge-graph retrieval shared by Ask and Copilot.
    /// Six tools since the spec-046 consolidation (ADR-013); the former
    /// get_entity_properties / get_entity_timeline / get_relationship_types are
    /// <see cref="GetEntityDetails"/>, and get_entity_relationships / traverse_graph /
    /// get_lineage / find_connections are the modes of <see cref="GetRelationships"/>.
    /// </summary>
    public static class GraphRAG
    {
        public const string SearchEntities = "search_entities";
        public const string GetEntityDetails = "get_entity_details";
        public const string GetRelationships = "get_relationships";
        public const string FindEntitiesByYear = "find_entities_by_year";
        public const string GetGalaxyYear = "get_galaxy_year";
        public const string SemanticSearch = "semantic_search";
    }

    /// <summary><see cref="DataExplorerToolkit"/> — raw <c>raw.pages</c> fallback (Ask only).</summary>
    public static class DataExplorer
    {
        public const string SearchPages = "search_pages";
        public const string GetPage = "get_page";
    }

    /// <summary>
    /// <see cref="KGAnalyticsToolkit"/> — aggregation and discovery over the KG, shared by Ask
    /// and Copilot. <see cref="CountEntities"/> covers every former count_*/group_* tool;
    /// <see cref="DescribeSchema"/> every former list_*/describe_* tool.
    /// </summary>
    public static class KGAnalytics
    {
        public const string CountEntities = "count_entities";
        public const string TopConnectedEntities = "top_connected_entities";
        public const string CountByYearRange = "count_by_year_range";
        public const string DescribeSchema = "describe_schema";
    }

    /// <summary>
    /// <see cref="OntologyToolkit"/> — spec 048 research prototype, registered only when
    /// <c>Settings.AgentOntologyMode</c> includes <c>Paths</c>. Not part of the ADR-013 budget.
    /// </summary>
    public static class Ontology
    {
        public const string FollowPath = "follow_path";
    }

    /// <summary>Wiki / external search tools registered outside the toolkit classes.</summary>
    public static class Wiki
    {
        public const string KeywordSearch = "keyword_search";
    }
}
