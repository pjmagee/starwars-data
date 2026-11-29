using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.AI;

namespace StarWarsData.Tests.Infrastructure.Evals;

/// <summary>
/// The Copilot's client-side (frontend) tools as the browser declares them, with <b>scripted</b>
/// local execution (spec 046 FR-7). In production these <see cref="AIFunction"/>s are created
/// inline by the Blazor pages (<c>GalaxyMapUnified.razor</c>, <c>KnowledgeGraph.razor</c>,
/// <c>Timeline.razor</c>) and by <c>WookieepediaArticleToolFactory</c>, and travel to the server
/// as AG-UI tool declarations on every turn. The Frontend project cannot be referenced from
/// tests, so each declaration is mirrored here with the <b>same name, description and lambda
/// signature</b> (the JSON schema the model sees is derived from the signature, so it matches).
/// <para>
/// Drift guard: <c>CopilotPageToolCatalogTests</c> (Unit tier) re-parses the razor sources and
/// fails when a name, description or parameter list here no longer matches the page.
/// </para>
/// </summary>
public static class CopilotPageToolCatalog
{
    /// <summary>Page slugs (as passed to <c>PageControlService.Register</c>) that have a catalog.</summary>
    public static readonly IReadOnlyList<string> Pages = ["galaxy_map", "knowledge_graph", "timeline"];

    /// <summary>The page-control tools registered by <paramref name="page"/>, bound to <paramref name="script"/>.</summary>
    public static IReadOnlyList<AIFunction> Create(string page, PageToolScript script) =>
        page switch
        {
            "galaxy_map" => GalaxyMap(script),
            "knowledge_graph" => KnowledgeGraph(script),
            "timeline" => Timeline(script),
            _ => throw new ArgumentException($"No page-tool catalog for page '{page}'. Known: {string.Join(", ", Pages)}", nameof(page)),
        };

    static IReadOnlyList<AIFunction> GalaxyMap(PageToolScript s) =>
        [
            AIFunctionFactory.Create(
                (int pageId, string? name = null) => s.Invoke("galaxy_map_navigate", ("pageId", pageId), ("name", name)),
                name: "galaxy_map_navigate",
                description: "Centre the galaxy map on a System, CelestialBody (planet/moon), Sector, Region, or TradeRoute. Provide the entity's pageId (look it up first via search_entities) and optionally its display name for the confirmation message. Use this when the user asks you to take them to, show, or navigate to a place on the map — do not just describe it in prose."
            ),
            AIFunctionFactory.Create(() => s.Invoke("galaxy_map_go_overview"), name: "galaxy_map_go_overview", description: "Zoom the galaxy map all the way out to the overview (full galaxy)."),
            AIFunctionFactory.Create(
                () => s.Invoke("galaxy_map_go_back"),
                name: "galaxy_map_go_back",
                description: "Step the galaxy map back one drill-down level (e.g. from a system back to its sector)."
            ),
            AIFunctionFactory.Create(
                (string mode) => s.Invoke("galaxy_map_set_mode", ("mode", mode)),
                name: "galaxy_map_set_mode",
                description: "Switch the galaxy map between 'explore' (default geography, drill-down) and 'timeline' (per-year territory + event heatmap overlays). Argument: mode = 'explore' | 'timeline'."
            ),
            AIFunctionFactory.Create(
                (string region, bool visible) => s.Invoke("galaxy_map_toggle_region", ("region", region), ("visible", visible)),
                name: "galaxy_map_toggle_region",
                description: "Show or hide a named region overlay on the galaxy map (e.g. Core Worlds, Outer Rim Territories). Idempotent on the desired state. Args: region (name), visible (true/false)."
            ),
            AIFunctionFactory.Create(() => s.Invoke("galaxy_map_show_all_regions"), name: "galaxy_map_show_all_regions", description: "Make every region overlay visible on the galaxy map."),
            AIFunctionFactory.Create(
                () => s.Invoke("galaxy_map_hide_all_regions"),
                name: "galaxy_map_hide_all_regions",
                description: "Hide every region overlay on the galaxy map (useful before highlighting one specific region)."
            ),
            AIFunctionFactory.Create(
                (string sector) => s.Invoke("galaxy_map_highlight_sector", ("sector", sector)),
                name: "galaxy_map_highlight_sector",
                description: "Flash-highlight the grid cells that belong to a named sector. Argument: sector (name)."
            ),
            AIFunctionFactory.Create(
                (int pageId) => s.Invoke("galaxy_map_open_details", ("pageId", pageId)),
                name: "galaxy_map_open_details",
                description: "Open the right-hand details panel and load the info card for the entity with this pageId."
            ),
            AIFunctionFactory.Create(() => s.Invoke("galaxy_map_close_details"), name: "galaxy_map_close_details", description: "Close the right-hand details panel."),
            AIFunctionFactory.Create(
                (bool? fullscreen = null) => s.Invoke("galaxy_map_toggle_fullscreen", ("fullscreen", fullscreen)),
                name: "galaxy_map_toggle_fullscreen",
                description: "Enter or exit fullscreen for the galaxy map. Optional arg 'fullscreen' (true/false); omit to toggle."
            ),
            AIFunctionFactory.Create(
                (int year) => s.Invoke("galaxy_map_set_year", ("year", year)),
                name: "galaxy_map_set_year",
                description: "Jump the Timeline mode to a specific galactic year (BBY = negative, ABY = positive). Auto-switches to Timeline mode first if needed. Arg: year (int)."
            ),
            AIFunctionFactory.Create(
                (string lens) => s.Invoke("galaxy_map_set_lens", ("lens", lens)),
                name: "galaxy_map_set_lens",
                description: "Filter the Timeline mode's event overlay by lens (Battles, Politics, Trade, etc.) or 'All' to clear. Auto-switches to Timeline mode first if needed. Arg: lens (name)."
            ),
            AIFunctionFactory.Create(
                (bool playing, int? fromYear = null) => s.Invoke("galaxy_map_play_timeline", ("playing", playing), ("fromYear", fromYear)),
                name: "galaxy_map_play_timeline",
                description: "Start or pause the Timeline mode's per-year autoplay. Args: playing (true/false), optional fromYear (int) to jump first."
            ),
        ];

    static IReadOnlyList<AIFunction> KnowledgeGraph(PageToolScript s) =>
        [
            AIFunctionFactory.Create(
                (string tab) => s.Invoke("knowledge_graph_switch_tab", ("tab", tab)),
                name: "knowledge_graph_switch_tab",
                description: "Switch between the 'nodes' (entities) and 'edges' (relationship labels) tabs. Arg: tab ('nodes' or 'edges')."
            ),
            AIFunctionFactory.Create(
                (
                    string? search = null,
                    string? type = null,
                    string? relationship = null,
                    string? semantic = null,
                    string? calendar = null,
                    int? yearFrom = null,
                    int? yearTo = null,
                    bool? temporalOnly = null
                ) =>
                    s.Invoke(
                        "knowledge_graph_set_node_filters",
                        ("search", search),
                        ("type", type),
                        ("relationship", relationship),
                        ("semantic", semantic),
                        ("calendar", calendar),
                        ("yearFrom", yearFrom),
                        ("yearTo", yearTo),
                        ("temporalOnly", temporalOnly)
                    ),
                name: "knowledge_graph_set_node_filters",
                description: "Apply any combination of Nodes-tab filters. All args optional; pass only what should change. search: text matched against entity names. type: entity type (e.g. 'Starship', 'Character', 'Battle') — resolved by substring. relationship: edge label (e.g. 'affiliated_with', 'destroyed') — resolved by substring. semantic: temporal dimension ('lifespan', 'conflict', 'construction', 'creation', 'institutional', 'publication', 'usage'). calendar: 'galactic' (in-universe BBY/ABY), 'real' (real-world year), or empty for both. yearFrom / yearTo: SIGNED years — negative = BBY, positive = ABY in galactic mode; absolute in real/all. temporalOnly: when true, only nodes with temporal data are returned. Pass an empty string to clear an individual text filter."
            ),
            AIFunctionFactory.Create(
                (string? search = null, string? fromType = null, string? toType = null, long? minCount = null) =>
                    s.Invoke("knowledge_graph_set_edge_filters", ("search", search), ("fromType", fromType), ("toType", toType), ("minCount", minCount)),
                name: "knowledge_graph_set_edge_filters",
                description: "Apply any combination of Edges-tab filters (relationship-label statistics). search: substring of the label name. fromType / toType: entity types on either side of the relationship (resolved by substring). minCount: hide labels with fewer than this many edges. Pass an empty string to clear an individual text filter."
            ),
            AIFunctionFactory.Create(
                () => s.Invoke("knowledge_graph_clear_filters"),
                name: "knowledge_graph_clear_filters",
                description: "Reset every filter on both the Nodes and Edges tabs to its default."
            ),
            AIFunctionFactory.Create(
                (int? limit = null) => s.Invoke("knowledge_graph_list_nodes", ("limit", limit)),
                name: "knowledge_graph_list_nodes",
                description: "Read the first page of nodes matching the current Nodes-tab filters. Each line includes the pageId, name, type, continuity, and temporal range. Use this to find the right node by reading the list and picking the one that matches the user's phrasing. Optional 'limit' caps the output (default 20, max 50)."
            ),
            AIFunctionFactory.Create(
                (int? limit = null) => s.Invoke("knowledge_graph_list_edges", ("limit", limit)),
                name: "knowledge_graph_list_edges",
                description: "Read the most common relationship labels matching the current Edges-tab filters. Each line includes the label, edge count, and dominant from/to entity types. Optional 'limit' caps the output (default 20, max 50)."
            ),
            AIFunctionFactory.Create(
                (int pageId, string? name = null) => s.Invoke("knowledge_graph_open_node", ("pageId", pageId), ("name", name)),
                name: "knowledge_graph_open_node",
                description: "Navigate to a node's detail page by pageId. Get the pageId from knowledge_graph_list_nodes. Optional 'name' is used in the confirmation message."
            ),
        ];

    static IReadOnlyList<AIFunction> Timeline(PageToolScript s) =>
        [
            AIFunctionFactory.Create(
                (string realm) => s.Invoke("timeline_set_realm", ("realm", realm)),
                name: "timeline_set_realm",
                description: "Switch the timeline tab. Args: realm = 'Star Wars' (in-universe BBY/ABY events, eras apply) or 'Real World' (real-world publication dates, no era filter)."
            ),
            AIFunctionFactory.Create(
                () => s.Invoke("timeline_list_eras"),
                name: "timeline_list_eras",
                description: "List every available era and its year range on the Star Wars tab. CALL THIS ONLY when you don't already know the era names the user mentioned. Do not call it every turn."
            ),
            AIFunctionFactory.Create(
                (string? fromEra = null, string? toEra = null) => s.Invoke("timeline_set_eras", ("fromEra", fromEra), ("toEra", toEra)),
                name: "timeline_set_eras",
                description: "Set the era range (From / To inclusive) on the Star Wars tab, then reload events. Args: fromEra (string, optional) and toEra (string, optional). Pass both null to clear. Use the user's era phrasing — e.g. 'Republic Era', 'High Republic Era', 'Imperial Era'. If you don't already know what's valid, call timeline_list_eras first."
            ),
            AIFunctionFactory.Create(
                () => s.Invoke("timeline_list_categories"),
                name: "timeline_list_categories",
                description: "List every available event-category on the active timeline tab. CALL THIS ONLY when the user's request uses words you cannot map to a known category (e.g. 'unrest', 'first contact'). Common categories like Battle, Treaty, War, Mission, Duel, Character, Government, Election, Disease are usually safe to set directly."
            ),
            AIFunctionFactory.Create(
                (string[] categories) => s.Invoke("timeline_set_categories", ("categories", categories)),
                name: "timeline_set_categories",
                description: "Replace the event-category multi-select and reload events. Pass an empty array to clear. Args: categories (string array, e.g. ['Battle','Treaty']). Use category names verbatim from the chip set; if uncertain, call timeline_list_categories first."
            ),
            AIFunctionFactory.Create(
                (int pageId) => s.Invoke("timeline_select_event", ("pageId", pageId)),
                name: "timeline_select_event",
                description: "Open (focus) a specific event on the active timeline by its KG pageId. Scrolls it into view, outlines it, and updates the SUBJECT envelope so follow-up questions resolve against that event. Arg: pageId (int). Call it directly; if the event is not in the loaded slice the reply names the filters to set (timeline_set_categories / timeline_set_eras) before calling it again."
            ),
        ];

    /// <summary>
    /// SP-4 global tool family (spec 043) — sent on every Copilot turn regardless of page.
    /// Mirrors <c>WookieepediaArticleToolFactory</c> (same description, same
    /// <c>(int? pageId, string? title, CancellationToken)</c> signature).
    /// </summary>
    public const string Sp4OpenWookieepediaArticle = "sp4_open_wookieepedia_article";

    public const string Sp4OpenWookieepediaArticleDescription = """
        Open the Wookieepedia article for a subject in an in-app modal. The modal shows the
        article body only (no Fandom site chrome). Use this when the user asks to "show",
        "open", "pop up", or "pull up" a Wookieepedia article, or expresses a desire to read
        the underlying source for an entity.

        Argument guidance: prefer `pageId` when you have one from a prior search_entities
        result — it resolves deterministically. Otherwise pass `title` as
        the canonical Wookieepedia page title (e.g. "Coruscant", "Darth Maul", "Battle of
        Yavin") — what the user would type into Wookieepedia's search box.

        After this tool returns, narrate ONE short sentence about what you opened.
        Do NOT echo the tool name or the raw return string in your prose.
        """;

    // The Frontend passes its ASP.NET JsonOptions.SerializerOptions (web defaults).
    static readonly JsonSerializerOptions WebOptions = new(JsonSerializerDefaults.Web) { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };

    public static IReadOnlyList<AIFunction> Global(PageToolScript s) =>
        [
            AIFunctionFactory.Create(
                (int? pageId = null, string? title = null, CancellationToken cancellationToken = default) =>
                    Task.FromResult(s.Invoke(Sp4OpenWookieepediaArticle, ("pageId", pageId), ("title", title))),
                Sp4OpenWookieepediaArticle,
                Sp4OpenWookieepediaArticleDescription,
                serializerOptions: WebOptions
            ),
        ];
}
