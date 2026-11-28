using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using OpenAI;
using StarWarsData.Models;
using StarWarsData.Services;
using StarWarsData.Services.AI.Guardrails;

namespace StarWarsData.Services.AI;

/// <summary>
/// Shared helpers to assemble the tool list for AskAIAgent / CopilotAgent / test fixtures
/// without duplicating the keyword_search wrapper, MCP filter logic, or classifier client setup.
/// </summary>
public static class AgentToolCatalog
{
    /// <summary>
    /// Adds the wiki keyword_search tool using the canonical name and production description.
    /// </summary>
    public static void AddKeywordSearch(List<AITool> tools, StarWarsWikiSearchProvider wikiSearchProvider, JsonSerializerOptions? serializerOptions = null)
    {
        if (serializerOptions is null)
        {
            tools.Add(
                AIFunctionFactory.Create(
                    (string query, CancellationToken ct) => wikiSearchProvider.SearchAsync(query, ct),
                    ToolNames.Wiki.KeywordSearch,
                    """
                    Keyword search over wiki page titles and content. Fast, no AI cost.
                    Best for exact name lookups. For why/how/explain questions, use semantic_search instead.
                    """
                )
            );
        }
        else
        {
            tools.Add(
                AIFunctionFactory.Create(
                    (string query, CancellationToken ct) => wikiSearchProvider.SearchAsync(query, ct),
                    ToolNames.Wiki.KeywordSearch,
                    """
                    Keyword search over wiki page titles and content. Fast, no AI cost.
                    Best for exact name lookups. For why/how/explain questions, use semantic_search instead.
                    """,
                    serializerOptions: serializerOptions
                )
            );
        }
    }

    /// <summary>The MongoDB MCP tools an agent may ever be given (names after '-' → '_').</summary>
    static readonly HashSet<string> s_mcpReadToolNames = new(StringComparer.OrdinalIgnoreCase) { MongoReadToolGuard.Find, MongoReadToolGuard.Aggregate, MongoReadToolGuard.Count };

    /// <summary>
    /// Adds the read-only MongoDB MCP tools (find / aggregate / count) — but only when
    /// <see cref="SettingsOptions.AgentMongoReadToolsEnabled"/> is on, and only wrapped in
    /// <see cref="GuardedMongoReadFunction"/>: the database is injected server-side and the
    /// collection must be on the public-corpus allowlist (spec 046 FR-2, ADR-013).
    ///
    /// Off by default: across 149 real turns the unscoped tools were used once and failed both
    /// times, while letting a prompt injection read any collection (other users' chat.sessions).
    /// </summary>
    public static void AddMcpReadTools(List<AITool> tools, McpClient? mcpClient, SettingsOptions settings, ILogger? logger = null)
    {
        if (mcpClient is null || !settings.AgentMongoReadToolsEnabled)
            return;

        var guard = MongoReadToolGuard.ForPublicCorpus(settings.DatabaseName);
        var mcpTools = mcpClient.ListToolsAsync().GetAwaiter().GetResult();
        tools.AddRange(mcpTools.Select(t => t.WithName(t.Name.Replace('-', '_'))).Where(t => s_mcpReadToolNames.Contains(t.Name)).Select(t => (AITool)new GuardedMongoReadFunction(t, guard, logger)));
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
