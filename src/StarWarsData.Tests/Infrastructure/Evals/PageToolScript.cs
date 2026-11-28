using System.Globalization;

namespace StarWarsData.Tests.Infrastructure.Evals;

/// <summary>One client-side (page-control) tool invocation executed by the scripted "browser".</summary>
public sealed record PageToolInvocation(string Name, IReadOnlyDictionary<string, object?> Arguments);

/// <summary>
/// Scripted stand-in for the Blazor page behind the Copilot's frontend tools: records every
/// invocation and answers with the page's success-path string (or a per-case override from the
/// golden set, e.g. the rows <c>knowledge_graph_list_nodes</c> would show).
/// </summary>
public sealed class PageToolScript(IReadOnlyDictionary<string, string>? overrides = null)
{
    readonly Lock _gate = new();
    readonly List<PageToolInvocation> _invocations = [];

    public IReadOnlyList<PageToolInvocation> Invocations
    {
        get
        {
            lock (_gate)
                return [.. _invocations];
        }
    }

    public string Invoke(string name, params (string Name, object? Value)[] args)
    {
        var map = args.ToDictionary(a => a.Name, a => a.Value);
        lock (_gate)
            _invocations.Add(new PageToolInvocation(name, map));
        if (overrides is not null && overrides.TryGetValue(name, out var scripted))
            return scripted;
        return DefaultResult(name, map);
    }

    /// <summary>Success-path return strings copied from the page handlers.</summary>
    static string DefaultResult(string name, Dictionary<string, object?> a)
    {
        string S(string key) => Convert.ToString(a.GetValueOrDefault(key), CultureInfo.InvariantCulture) ?? "";
        bool B(string key) => a.GetValueOrDefault(key) is true;
        return name switch
        {
            "galaxy_map_navigate" => $"Navigated the galaxy map to {(string.IsNullOrWhiteSpace(S("name")) ? $"page #{S("pageId")}" : S("name"))} (pageId {S("pageId")}).",
            "galaxy_map_go_overview" => "Zoomed out to the galaxy overview.",
            "galaxy_map_go_back" => "Stepped back one level on the map.",
            "galaxy_map_set_mode" => S("mode").Trim().ToLowerInvariant() switch
            {
                "timeline" => "Switched to Timeline mode — per-year territory shading and events are now visible.",
                "explore" => "Switched to Explore mode — back to the default geography view.",
                var m => $"Unknown mode '{m}'. Use 'explore' (default geography) or 'timeline' (per-year territory + events).",
            },
            "galaxy_map_toggle_region" => B("visible") ? $"Showing the {S("region")} region overlay." : $"Hid the {S("region")} region overlay.",
            "galaxy_map_show_all_regions" => "All region overlays are now visible.",
            "galaxy_map_hide_all_regions" => "Hid all region overlays.",
            "galaxy_map_highlight_sector" => $"Highlighted the {S("sector")} sector on the map.",
            "galaxy_map_open_details" => $"Opened the details panel for pageId {S("pageId")}.",
            "galaxy_map_close_details" => "Closed the details panel.",
            "galaxy_map_toggle_fullscreen" => a.GetValueOrDefault("fullscreen") is false ? "Exited fullscreen." : "Galaxy map is now fullscreen.",
            "galaxy_map_set_year" => $"Jumped the timeline to year {S("year")} (closest available to {S("year")}).",
            "galaxy_map_set_lens" => S("lens").Equals("All", StringComparison.OrdinalIgnoreCase) ? "Cleared the lens filter — all events shown." : $"Filtered to the {S("lens")} lens.",
            "galaxy_map_play_timeline" => B("playing")
                ? (a.GetValueOrDefault("fromYear") is null ? "Started timeline autoplay." : $"Started timeline autoplay from year {S("fromYear")}.")
                : "Paused timeline autoplay.",

            "knowledge_graph_switch_tab" => S("tab").Trim().ToLowerInvariant().StartsWith('e')
                ? "Switched to the Edges tab. Use knowledge_graph_set_edge_filters to filter."
                : "Switched to the Nodes tab. Use knowledge_graph_set_node_filters to filter.",
            "knowledge_graph_set_node_filters" => "Applied node filters: " + Describe(a) + ".",
            "knowledge_graph_set_edge_filters" => "Applied edge filters: " + Describe(a) + ".",
            "knowledge_graph_clear_filters" => "Cleared all filters on the Nodes and Edges tabs.",
            "knowledge_graph_list_nodes" => "No nodes match the current filters.",
            "knowledge_graph_list_edges" => "No relationship labels match the current filters.",
            "knowledge_graph_open_node" => $"Opened the detail page for {(string.IsNullOrWhiteSpace(S("name")) ? $"node #{S("pageId")}" : S("name"))} (pageId {S("pageId")}).",

            "timeline_set_realm" => S("realm").Contains("real", StringComparison.OrdinalIgnoreCase) ? "Switched to the Real World timeline tab." : "Switched to the Star Wars timeline tab.",
            "timeline_list_eras" => """
                Eras available on the Star Wars tab (oldest first):
                - Dawn of the Jedi (25025 BBY–1032 BBY)
                - Old Republic (1032 BBY–500 BBY)
                - High Republic Era (500 BBY–100 BBY)
                - Fall of the Jedi (100 BBY–19 BBY)
                - Reign of the Empire (19 BBY–5 BBY)
                - Age of Rebellion (5 BBY–4 ABY)
                - New Republic Era (4 ABY–34 ABY)
                - Rise of the First Order (34 ABY–35 ABY)
                """,
            "timeline_set_eras" => a.GetValueOrDefault("fromEra") is null && a.GetValueOrDefault("toEra") is null
                ? "Cleared the era filter — showing every era."
                : $"Era filter set: from {(S("fromEra") is { Length: > 0 } f ? f : "(open)")} to {(S("toEra") is { Length: > 0 } t ? t : "(open)")}.",
            "timeline_list_categories" => """
                Categories available on the Star Wars tab (x = currently selected):
                [x] Battle
                [ ] Character
                [ ] Duel
                [ ] Election
                [ ] Government
                [ ] Mission
                [ ] Treaty
                [x] War
                """,
            "timeline_set_categories" => a.GetValueOrDefault("categories") is string[] { Length: > 0 } cats
                ? $"Set {cats.Length} categor{(cats.Length == 1 ? "y" : "ies")} on the Star Wars tab: {string.Join(", ", cats)}."
                : "Cleared all category filters on the Star Wars tab — no events will show until categories are set.",
            "timeline_select_event" => $"Focused the event with pageId {S("pageId")}. The user's next question will be answered with this event as the SUBJECT — "
                + "you can call get_entity_properties / get_entity_relationships on the pageId directly.",

            CopilotPageToolCatalog.Sp4OpenWookieepediaArticle => $"Opened article: {(S("title") is { Length: > 0 } title ? title : "#" + S("pageId"))}",
            _ => $"OK ({name}).",
        };
    }

    static string Describe(Dictionary<string, object?> a)
    {
        var set = a.Where(kv => kv.Value is not null and not "").Select(kv => $"{kv.Key}={Convert.ToString(kv.Value, CultureInfo.InvariantCulture)}").ToList();
        return set.Count == 0 ? "(no change)" : string.Join(", ", set);
    }
}
