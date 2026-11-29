using System.ComponentModel;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using StarWarsData.Models.Queries;
using StarWarsData.Services.AI.RequestContext;

namespace StarWarsData.Services;

/// <summary>
/// AI tools that emit UI component descriptors (tables, charts, graphs, timelines,
/// infoboxes, markdown, Aurebesh) consumed by the Blazor frontend. Ask agent only — the
/// Copilot sidebar has no render surface, so none of the shared data-tool descriptions
/// mention these tools (spec 046 FR-5, ADR-013).
///
/// These tools do not fetch data: the agent gathers facts with the data toolkits and then
/// calls one render_* tool to say HOW the answer is presented. The parameter names and the
/// returned descriptor shapes are a wire contract with <c>Ask.razor</c> — descriptions may be
/// tightened, signatures may not change.
/// </summary>
public class ComponentToolkit
{
    readonly IToolFilterContext _filter;

    /// <param name="filterContext">
    /// Ambient site filter. Graph descriptors default their <c>continuity</c> from it so a
    /// rendered graph honours the Canon/Legends filter even when the model omits the argument
    /// (<c>AskGraphView</c> sends no continuity at all for a blank descriptor value).
    /// </param>
    public ComponentToolkit(IToolFilterContext? filterContext = null) => _filter = filterContext ?? FixedToolFilterContext.None;

    /// <summary>
    /// The continuity a graph descriptor is drawn with: the site filter when there is one (an
    /// argument can never widen past it — ADR-013, amended 2026-11-28), otherwise an explicit
    /// Canon/Legends, otherwise null (no filter).
    /// </summary>
    ContinuityScope ResolveContinuity(string? explicitArg) => _filter.ResolveContinuity(explicitArg);

    const string ReferencesParamDescription =
        "Sources: one entry per entity shown (every row, slice or node — not a curated subset). Prefer {pageId} copied from a tool "
        + "result; the name and links are resolved for you. Use {title, url} only for a source with no pageId. Never invent either.";

    const string ContinuityParamDescription = "Omit: the site's continuity filter applies and cannot be widened. Canon or Legends narrows an unfiltered site.";

    const string MobileSummaryParamDescription = "Required. 3-6 markdown bullets with the actual numbers and key names in **bold** — shown instead of the visual on narrow screens.";

    [Description(
        """
        Render a paginated, browsable table of every page of one infobox type. The frontend loads
        the rows itself — pass only the type and 3-6 field labels to show as columns. For rows you
        gathered or computed yourself, use render_data_table.
        """
    )]
    public TableDescriptor RenderTable(
        [Description("Table title.")] string title,
        [Description("Infobox type, e.g. Character, Battle, Species, ForcePower.")] string infoboxType,
        [Description("Infobox field labels to show as columns, e.g. [\"Born\", \"Died\", \"Homeworld\"].")] List<string> fields,
        [Description("Optional text filter on page titles.")] string? search = null,
        [Description("Rows per page (default 25).")] int pageSize = 25,
        [Description(ReferencesParamDescription)] List<Reference>? references = null,
        [Description(MobileSummaryParamDescription)] string mobileSummary = ""
    )
    {
        return new TableDescriptor
        {
            Title = title,
            Collection = infoboxType,
            Fields = fields,
            Search = search,
            PageSize = pageSize,
            MobileSummary = mobileSummary,
            References = references,
        };
    }

    [Description(
        """
        Render a table from rows you pass in — lists, comparisons, aggregation results. Every cell
        must come from a tool result of this conversation.
        """
    )]
    public DataTableDescriptor RenderDataTable(
        [Description("Table title.")] string title,
        [Description("Column headers.")] List<string> columns,
        [Description("Rows; each row lists its cell values in column order.")] List<List<string>> rows,
        [Description(ReferencesParamDescription)] List<Reference>? references = null,
        [Description(MobileSummaryParamDescription)] string mobileSummary = ""
    )
    {
        return new DataTableDescriptor
        {
            Title = title,
            Columns = columns,
            Rows = rows,
            MobileSummary = mobileSummary,
            References = references,
        };
    }

    [Description(
        """
        Render a chart from numbers you pass in. Every value must come from a tool result of this
        conversation (count_entities, count_by_year_range, top_connected_entities,
        get_entity_details.relationshipCounts) — never estimated.
          Bar: ranking / top N · Pie, Donut, Rose: share of a whole · Line: trend over years or
          buckets · StackedBar: several series per category · Radar: entities compared on shared
          axes · TimeSeries: real calendar dates only.
        Category names go in xAxisLabels (Bar, Line, StackedBar, Radar) or labels (Pie, Donut,
        Rose), one per data value. Beyond 15 categories the smallest are folded into "Other".
        """
    )]
    public ChartDescriptor RenderChart(
        [Description("Bar, Line, Pie, Donut, Rose, StackedBar, TimeSeries or Radar.")] string chartType,
        [Description("Chart title.")] string title,
        [Description("Bar/Line/StackedBar: category names on the X axis, one per data value. Radar: axis names.")] List<string>? xAxisLabels = null,
        [Description("Pie/Donut/Rose: slice names, one per data value.")] List<string>? labels = null,
        [Description("All types except TimeSeries: [{ name, data: number[] }], one value per label.")] List<ChartSeries>? series = null,
        [Description("TimeSeries only: [{ name, data: [{ x: ISO date, y: number }] }].")] List<TimeSeriesChartSeries>? timeSeries = null,
        [Description(ReferencesParamDescription)] List<Reference>? references = null,
        [Description(MobileSummaryParamDescription)] string mobileSummary = ""
    )
    {
        if (!Enum.TryParse<AskChartType>(chartType, ignoreCase: true, out var parsedType))
            parsedType = AskChartType.Bar;

        var chart = new ChartDescriptor
        {
            Title = title,
            ChartType = parsedType,
            XAxisLabels = xAxisLabels,
            Labels = labels,
            Series = series,
            TimeSeries = timeSeries,
            MobileSummary = mobileSummary,
            References = references,
        };

        // Repair what can be repaired (names in the wrong parameter, mismatched lengths, too many
        // categories); reject — with the exact fix — what cannot. See ChartNormalizer.
        var changes = ChartNormalizer.Normalize(chart);
        if (changes.Count > 0)
            chart.Note = string.Join(" ", changes);
        return chart;
    }

    [Description(
        """
        Render an interactive relationship graph around one entity of ANY type (a Character, an
        organisation, a government, a family, a battle …); the frontend loads the edges itself
        from the labels you pass. `labels` must exist on the root entity — take them from
        get_entity_details.relationshipCounts or get_relationships.labelCounts — and include only
        those relevant to the question: every extra label widens the graph at each hop.
        layoutMode Tree for hierarchies (command structures, org charts, successions, a family
        drawn as a graph), Force for networks. The dedicated family-tree card is
        render_family_tree; a shortest path is render_path.
        """
    )]
    public GraphDescriptor RenderGraph(
        [Description("PageId of the root entity (from a tool result). Any entity type.")] int rootEntityId,
        [Description("Display name of the root entity.")] string rootEntityName,
        [Description("Graph title.")] string title,
        [Description("Relationship labels to traverse — existing on the root and relevant to the question. At least one.")] List<string> labels,
        [Description("Hops from the root: 1 direct only, 2 default, 3 for deep hierarchies.")] int maxDepth = 2,
        [Description("Subset of labels switched on initially. Omit to enable all.")] List<string>? enabledLabels = null,
        [Description("Tree (top-down hierarchy) or Force (network, default).")] string layoutMode = "Force",
        [Description(ContinuityParamDescription)] string? continuity = null,
        [Description(ReferencesParamDescription)] List<Reference>? references = null,
        [Description(MobileSummaryParamDescription)] string mobileSummary = ""
    )
    {
        if (!Enum.TryParse<GraphLayoutMode>(layoutMode, ignoreCase: true, out var parsedMode))
            parsedMode = GraphLayoutMode.Force;

        // Path mode is only valid via render_path — clamp to Force if misused here
        if (parsedMode == GraphLayoutMode.Path)
            parsedMode = GraphLayoutMode.Force;

        // A graph with no labels loads no edges: an empty canvas. Reject it with the fix.
        var cleanLabels = (labels ?? []).Where(l => !string.IsNullOrWhiteSpace(l)).Select(l => l.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (cleanLabels.Count == 0)
            throw new RenderArgumentException(
                "render_graph was not rendered: `labels` is empty, so the graph would have no edges. Pass the relationship labels to draw — read them from get_entity_details.relationshipCounts for the root entity — and call render_graph again."
            );

        var scope = ResolveContinuity(continuity);
        return new GraphDescriptor
        {
            Title = title,
            RootEntityId = rootEntityId,
            RootEntityName = rootEntityName,
            MaxDepth = maxDepth,
            Labels = cleanLabels,
            EnabledLabels = enabledLabels,
            LayoutMode = parsedMode,
            Continuity = scope.Arg,
            MobileSummary = mobileSummary,
            References = references,
            Note = scope.PolicyNote,
        };
    }

    [Description(
        """
        Render the shortest connection between two entities as a left-to-right chain. First call
        get_relationships(mode="path") and pass its `path` steps unchanged as pathSteps.
        """
    )]
    public GraphDescriptor RenderPath(
        [Description("Graph title.")] string title,
        [Description("PageId of the first entity.")] int fromEntityId,
        [Description("Name of the first entity.")] string fromEntityName,
        [Description("PageId of the second entity.")] int toEntityId,
        [Description("Name of the second entity.")] string toEntityName,
        [Description("The `path` array from get_relationships(mode=\"path\"), unchanged.")] List<PathStepInput> pathSteps,
        [Description(ContinuityParamDescription)] string? continuity = null,
        [Description(ReferencesParamDescription)] List<Reference>? references = null,
        [Description(MobileSummaryParamDescription)] string mobileSummary = ""
    )
    {
        var scope = ResolveContinuity(continuity);
        return new GraphDescriptor
        {
            Title = title,
            RootEntityId = fromEntityId,
            RootEntityName = fromEntityName,
            MaxDepth = pathSteps.Count,
            Labels = pathSteps.Select(s => s.Label).Distinct().ToList(),
            LayoutMode = GraphLayoutMode.Path,
            Continuity = scope.Arg,
            Note = scope.PolicyNote,
            MobileSummary = mobileSummary,
            PathData = new PathData
            {
                FromId = fromEntityId,
                FromName = fromEntityName,
                ToId = toEntityId,
                ToName = toEntityName,
                Steps = pathSteps
                    .Select(s => new PathStep
                    {
                        FromId = s.FromId,
                        FromName = s.FromName,
                        FromType = s.FromType,
                        ToId = s.ToId,
                        ToName = s.ToName,
                        ToType = s.ToType,
                        Label = s.Label,
                        Evidence = s.Evidence,
                    })
                    .ToList(),
            },
            References = references,
        };
    }

    [Description(
        """
        Render a generation-aligned family tree (spouses paired, children below) around ONE focal
        Character — for kinship questions: family tree, ancestry, lineage, parents, children,
        spouse. The tree grows outwards from that person, so for a whole family ("the
        Skywalkers") root it on a central member: search_entities lists a Family's `members`,
        most central first. A Family, organisation or story page itself cannot be the root.
        Kinship labels are fixed server-side, so there is no labels parameter. Not for
        hierarchies or command structures — those are render_graph with layoutMode Tree.
        """
    )]
    public FamilyTreeDescriptor RenderFamilyTree(
        [Description("PageId of the focal Character (from search_entities: a Character match, or one of a Family's `members`).")] int rootEntityId,
        [Description("Display name of the focal Character.")] string rootEntityName,
        [Description("Caption above the tree.")] string title,
        [Description(MobileSummaryParamDescription)] string mobileSummary,
        [Description("Generations to expand each way, 1-5 (default 3).")] int maxDepth = 3,
        [Description(ContinuityParamDescription)] string? continuity = null,
        [Description(ReferencesParamDescription)] List<Reference>? references = null
    )
    {
        // Hard-clamp maxDepth to the server-side range [1..5]. Silent clamp, not an error —
        // mirrors the endpoint's behaviour (contracts/family-tree-endpoint.md § Query parameters).
        var clampedDepth = Math.Clamp(maxDepth, 1, 5);

        // Metadata-only descriptor. The frontend's FamilyTreeView fetches the projection
        // from GET /api/RelationshipGraph/family-tree/{rootEntityId} using these fields,
        // exactly the way RenderGraph hands off to AskGraphView. People/Kinship/Limitations
        // are populated client-side after the projection lands; the tool itself does not
        // call the endpoint or fabricate kinship data.
        var scope = ResolveContinuity(continuity);
        return new FamilyTreeDescriptor
        {
            Title = title,
            RootEntityId = rootEntityId,
            RootEntityName = rootEntityName,
            MaxDepth = clampedDepth,
            Continuity = scope.Arg,
            MobileSummary = mobileSummary,
            References = references,
            Note = scope.PolicyNote,
        };
    }

    [Description(
        """
        Render a paginated, browsable timeline of dated events — for "timeline / chronology of …"
        requests. The frontend loads the events itself: pass the categories and an optional year
        range. To answer what existed or was released in a year, query find_entities_by_year first.
          calendar "Galactic" (default): in-universe dates. yearFrom/yearTo are positive magnitudes
          with yearFromDemarcation/yearToDemarcation = "BBY" or "ABY".
          calendar "Real": real-world release dates. yearFrom/yearTo are CE years; no demarcation.
        Categories are entity type names (Battle, War, Character, Government; Book, Movie,
        VideoGame, TelevisionSeries, ComicBook …); describe_schema lists them as timelineCategories.
        """
    )]
    public TimelineDescriptor RenderTimeline(
        [Description("Timeline title.")] string title,
        [Description("Timeline categories (entity type names), e.g. [\"Battle\", \"War\"] or [\"Book\", \"Movie\"].")] List<string> categories,
        [Description("Year groups per page (default 15).")] int pageSize = 15,
        [Description("Galactic (default) or Real.")] string? calendar = null,
        [Description("Range start. Galactic: magnitude, e.g. 41 with yearFromDemarcation BBY. Real: CE year, e.g. 1977.")] float? yearFrom = null,
        [Description("BBY or ABY for yearFrom (Galactic only).")] string? yearFromDemarcation = null,
        [Description("Range end, same form as yearFrom.")] float? yearTo = null,
        [Description("BBY or ABY for yearTo (Galactic only).")] string? yearToDemarcation = null,
        [Description("Optional text filter on event titles, e.g. \"Skywalker\".")] string? search = null,
        [Description(ReferencesParamDescription)] List<Reference>? references = null,
        [Description(MobileSummaryParamDescription)] string mobileSummary = ""
    )
    {
        // Normalise the calendar argument so downstream string-compares are stable.
        // Unknown values fall back to null (server default = Galactic) rather than erroring
        // so a slightly off-spec model response still produces a valid timeline.
        var normalizedCalendar = calendar switch
        {
            null => null,
            _ when string.Equals(calendar, "Real", StringComparison.OrdinalIgnoreCase) => "Real",
            _ when string.Equals(calendar, "Galactic", StringComparison.OrdinalIgnoreCase) => "Galactic",
            _ => null,
        };

        return new TimelineDescriptor
        {
            Title = title,
            Categories = categories,
            PageSize = pageSize,
            Calendar = normalizedCalendar,
            YearFrom = yearFrom,
            YearFromDemarcation = yearFromDemarcation,
            YearTo = yearTo,
            YearToDemarcation = yearToDemarcation,
            Search = search,
            MobileSummary = mobileSummary,
            References = references,
        };
    }

    [Description(
        """
        Render wiki-style infobox cards for one or more entities — side by side for a comparison.
        Use for "tell me about X" and "compare X and Y". pageIds come from search_entities.
        """
    )]
    public InfoboxDescriptor RenderInfobox(
        [Description("Title, e.g. \"Mace Windu\" or \"Yoda vs Count Dooku\".")] string title,
        [Description("PageIds of the entities to show (from search_entities).")] List<int> pageIds,
        [Description(ReferencesParamDescription)] List<Reference>? references = null,
        [Description(MobileSummaryParamDescription)] string mobileSummary = ""
    )
    {
        return new InfoboxDescriptor
        {
            Title = title,
            PageIds = pageIds,
            MobileSummary = mobileSummary,
            References = references,
        };
    }

    [Description(
        """
        Render a prose answer as markdown sections — the default for narrative, explanations and
        summaries. Link each entity on its own name the first time it appears, [Name](wikiUrl),
        using wikiUrls from tool results; never a bare URL. Do not write a Sources list inside the
        content — pass `references` and the frontend renders it. `sourcePageTitle` is only for a
        section quoted from a single page.
        """
    )]
    public TextDescriptor RenderText(
        [Description("Title of the answer.")] string title,
        [Description("Sections: each has a plain-text heading and a markdown content body.")] List<TextSection> sections,
        [Description(ReferencesParamDescription)] List<Reference>? references = null
    )
    {
        // Sanitize markdown content from common AI formatting issues
        foreach (var section in sections)
        {
            if (section.Content is not null)
                section.Content = SanitizeMarkdown(section.Content);
        }

        return new TextDescriptor
        {
            Title = title,
            Sections = sections,
            References = references,
        };
    }

    /// <summary>
    /// Fix common AI markdown formatting issues so MudMarkdown renders correctly.
    /// </summary>
    static string SanitizeMarkdown(string md)
    {
        // Normalize line endings to \n
        md = md.Replace("\r\n", "\n").Replace("\r", "\n");

        // Strip zero-width Unicode characters that break emphasis/list parsing
        md = Regex.Replace(md, "[\u200B\u200C\u200D\uFEFF\u00AD]", "");

        // Strip code fence wrappers if the AI wrapped the whole content in ```markdown
        md = Regex.Replace(md, @"^\s*```\s*(?:markdown|md)?\s*\n([\s\S]*?)\n\s*```\s*$", "$1");

        // Ensure blank line before bullet lists (required for CommonMark)
        md = Regex.Replace(md, @"([^\n])\n(- |\* |\d+\. )", "$1\n\n$2");

        // Ensure blank line before bold-text sub-headings on their own line
        // e.g. "some text\n**Heading**\n" → "some text\n\n**Heading**\n"
        md = Regex.Replace(md, @"([^\n])\n(\*\*[^*\n]+\*\*)\n", "$1\n\n$2\n");

        // Fix headings missing space after # (e.g. ##Title → ## Title)
        md = Regex.Replace(md, @"^(#{1,6})([^ #\n])", "$1 $2", RegexOptions.Multiline);

        // Fix broken links with space before paren: [text] (url) → [text](url)
        md = Regex.Replace(md, @"\]\s+\(", "](");

        return md;
    }

    [Description(
        """
        Render text in Aurebesh, the Star Wars alphabet. Write plain English (markdown allowed) —
        the frontend converts it; do not transliterate.
        """
    )]
    public AurebeshDescriptor RenderAurebesh(
        [Description("Title, shown in normal lettering.")] string title,
        [Description("Plain English text (markdown allowed).")] string text,
        [Description(ReferencesParamDescription)] List<Reference>? references = null
    )
    {
        if (text is not null)
            text = SanitizeMarkdown(text);

        return new AurebeshDescriptor
        {
            Title = title,
            Text = text ?? "",
            References = references,
        };
    }

    // Pass the AGUI-hosting JsonSerializerOptions through every AIFunctionFactory.Create
    // so argument deserialization and result serialization share a type-info chain with
    // the AGUI wire layer. Without this, complex parameters (List<Reference>, List<int>,
    // our descriptor POCOs) can fail argument binding and M.E.AI substitutes a raw
    // 'Error: Function failed.' string which AGUI hosting then writes raw to the wire
    // and the AGUI client chokes on. See backend-tool-rendering tutorial.
    //
    // We additionally layer scalar coercion on top (number/bool→string, string/null→double)
    // because the model emits years-as-numbers in xAxisLabels/labels and numeric cells in
    // data-table rows — both of which STJ rejects by default, reproducing the exact same
    // Design-041 'malformed response' failure. See ComponentToolkitJsonCoercion.
    //
    // Coercion handles the COMMON model-arg-shape mismatches so the tools BIND and render.
    // The remaining safety net (any un-anticipated shape that still throws degrades to a JSON
    // error result instead of an unquoted 'Error: Function failed' string that breaks the AGUI
    // wire) lives in ToolCallBudgetMiddleware — the function-invocation middleware that
    // provably wraps every tool call. (An AIFunction-subclass wrapper here does NOT fire in the
    // AGUI/FIC invocation path, so the middleware is the reliable chokepoint.) See
    // ComponentToolkitJsonCoercion and ToolCallBudgetMiddleware's render_* catch.
    public List<AITool> AsAIFunctions(JsonSerializerOptions serializerOptions)
    {
        var tolerantOptions = ComponentToolkitJsonCoercion.CreateTolerant(serializerOptions);
        return
        [
            AIFunctionFactory.Create(RenderTable, ToolNames.Component.RenderTable, serializerOptions: tolerantOptions),
            AIFunctionFactory.Create(RenderDataTable, ToolNames.Component.RenderDataTable, serializerOptions: tolerantOptions),
            AIFunctionFactory.Create(RenderChart, ToolNames.Component.RenderChart, serializerOptions: tolerantOptions),
            AIFunctionFactory.Create(RenderGraph, ToolNames.Component.RenderGraph, serializerOptions: tolerantOptions),
            AIFunctionFactory.Create(RenderPath, ToolNames.Component.RenderPath, serializerOptions: tolerantOptions),
            AIFunctionFactory.Create(RenderFamilyTree, ToolNames.Component.RenderFamilyTree, serializerOptions: tolerantOptions),
            AIFunctionFactory.Create(RenderTimeline, ToolNames.Component.RenderTimeline, serializerOptions: tolerantOptions),
            AIFunctionFactory.Create(RenderInfobox, ToolNames.Component.RenderInfobox, serializerOptions: tolerantOptions),
            AIFunctionFactory.Create(RenderText, ToolNames.Component.RenderMarkdown, serializerOptions: tolerantOptions),
            AIFunctionFactory.Create(RenderAurebesh, ToolNames.Component.RenderAurebesh, serializerOptions: tolerantOptions),
        ];
    }
}
