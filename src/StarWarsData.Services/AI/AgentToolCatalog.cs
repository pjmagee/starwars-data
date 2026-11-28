using System.Text.Json;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;
using OpenAI;
using StarWarsData.Models;
using StarWarsData.Services;
using StarWarsData.Services.AI.RequestContext;

namespace StarWarsData.Services.AI;

/// <summary>
/// Shared helpers to assemble the tool list for AskAIAgent / CopilotAgent / test fixtures
/// without duplicating the keyword_search wrapper, MCP filter logic, or classifier client setup.
/// </summary>
public static class AgentToolCatalog
{
    /// <summary>
    /// Model-facing description of <c>keyword_search</c>. Deliberately names only
    /// <c>search_entities</c> / <c>semantic_search</c>, which every agent that gets this tool also has.
    /// </summary>
    public const string KeywordSearchDescription = """
        Full-text keyword search over wiki article titles and text. Use for exact phrases, quotes
        and terms that are not entity names. To find an entity use search_entities; for meaning
        (why / how) use semantic_search.
        """;

    /// <summary>
    /// The Ask agent's server-side tool surface (spec 046 FR-5, ADR-013): 6 knowledge-graph
    /// retrieval tools, 4 aggregation/discovery tools, keyword search, 2 raw-page fallback
    /// tools and the 10 render tools — 23 in total (was 51). MongoDB MCP tools are added
    /// separately by the caller (<see cref="AddMcpReadTools"/>, owned by the data-safety track).
    /// Data tools come first; fallback and render tools last.
    /// </summary>
    public static List<AITool> BuildAskTools(
        GraphRAGToolkit graphRAG,
        KGAnalyticsToolkit kgAnalytics,
        DataExplorerToolkit dataExplorer,
        ComponentToolkit components,
        StarWarsWikiSearchProvider wikiSearchProvider,
        JsonSerializerOptions serializerOptions,
        IToolFilterContext? filterContext = null
    )
    {
        var tools = BuildCopilotTools(graphRAG, kgAnalytics, wikiSearchProvider, serializerOptions, filterContext);
        tools.AddRange(dataExplorer.AsAIFunctions(serializerOptions));
        tools.AddRange(components.AsAIFunctions(serializerOptions));
        return tools;
    }

    /// <summary>
    /// The Copilot's server-side tool surface: the 11 shared knowledge-graph tools (was 30).
    /// No render_* and no raw-page tools — and none of these tools' descriptions mention any
    /// (guarded by <c>AgentToolCatalogTests</c>). Page-control and <c>sp4_*</c> tools are
    /// client-side and arrive per request.
    /// </summary>
    public static List<AITool> BuildCopilotTools(
        GraphRAGToolkit graphRAG,
        KGAnalyticsToolkit kgAnalytics,
        StarWarsWikiSearchProvider wikiSearchProvider,
        JsonSerializerOptions serializerOptions,
        IToolFilterContext? filterContext = null
    )
    {
        var tools = new List<AITool>();
        tools.AddRange(graphRAG.AsAIFunctions(serializerOptions));
        tools.AddRange(kgAnalytics.AsAIFunctions(serializerOptions));
        AddKeywordSearch(tools, wikiSearchProvider, serializerOptions, filterContext);
        return tools;
    }

    /// <summary>
    /// Adds the wiki keyword_search tool using the canonical name and production description.
    /// The search is restricted to the ambient continuity from <paramref name="filterContext"/>
    /// (none → no filter), like every other agent tool.
    /// </summary>
    public static void AddKeywordSearch(List<AITool> tools, StarWarsWikiSearchProvider wikiSearchProvider, JsonSerializerOptions? serializerOptions = null, IToolFilterContext? filterContext = null)
    {
        Func<string, CancellationToken, Task<WikiSearchResult>> search = (query, ct) => wikiSearchProvider.SearchAsync(query, filterContext.ResolveContinuity(null).Filter, ct);
        tools.Add(
            serializerOptions is null
                ? AIFunctionFactory.Create(search, ToolNames.Wiki.KeywordSearch, KeywordSearchDescription)
                : AIFunctionFactory.Create(search, ToolNames.Wiki.KeywordSearch, KeywordSearchDescription, serializerOptions: serializerOptions)
        );
    }

    /// <summary>
    /// Adds the filtered read-only MCP tools (find/aggregate/count) if an McpClient is present.
    /// </summary>
    public static void AddMcpReadTools(List<AITool> tools, McpClient? mcpClient)
    {
        if (mcpClient is not null)
        {
            var allowedMcpTools = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "find", "aggregate", "count" };
            var mcpTools = mcpClient.ListToolsAsync().GetAwaiter().GetResult();
            tools.AddRange(mcpTools.Select(t => t.WithName(t.Name.Replace('-', '_'))).Where(t => allowedMcpTools.Contains(t.Name)).Cast<AITool>());
        }
    }

    /// <summary>
    /// Creates the lightweight classifier chat client used for the StarWarsTopicGuardrail.
    /// Always uses the server key (never BYOK) with OTel. Model = <see cref="SettingsOptions.ClassifierModel"/>,
    /// effort = <see cref="SettingsOptions.ClassifierReasoningEffort"/> — fixed, never raised by a
    /// "Think harder" request (ADR-012).
    /// </summary>
    public static IChatClient CreateClassifier(OpenAIClient openAiClient, SettingsOptions settings)
    {
        return new ChatClientBuilder(openAiClient.GetResponsesClient().AsIChatClient(settings.ClassifierModel))
            .Use(inner => new ReasoningEffortChatClient(inner, settings.ClassifierReasoningEffort))
            .Use(inner => new ServiceTierChatClient(inner, settings.OpenAiServiceTier))
            .UseOpenTelemetry(configure: t => t.EnableSensitiveData = true)
            .Build();
    }
}
