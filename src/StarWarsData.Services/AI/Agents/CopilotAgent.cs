using Microsoft.Agents.AI;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using MongoDB.Bson;
using MongoDB.Driver;
using OpenAI;
using StarWarsData.Models;
using StarWarsData.Services.AI;
using StarWarsData.Services.AI.Guardrails;
using StarWarsData.Services.AI.RequestContext;

namespace StarWarsData.Services.AI.Agents;

/// <summary>
/// Streaming chat agent served at <c>/copilot/stream</c> via the AGUI protocol.
/// Sibling to <see cref="AskAIAgent"/> but tuned for the in-page Copilot Sidebar:
/// text-first answers grounded in semantic search and KG retrieval, no render_* tools.
///
/// Toolkit is a strict subset of AskAI's:
///   - Wiki keyword + semantic search (<see cref="StarWarsWikiSearchProvider"/>, GraphRAG.semantic_search)
///   - Knowledge graph reads (GraphRAG, KGAnalytics — minus the "must end with render_*" guidance)
///   - Read-only Mongo MCP (find / aggregate / count) — only when
///     <c>Settings.AgentMongoReadToolsEnabled</c>, and then collection-allowlisted (ADR-014)
///
/// Excluded by design: <c>ComponentToolkit</c> (all <c>render_*</c> tools).
/// The sidebar surface has no rendering capability for them — keeping them off the
/// registry stops the agent from being tempted to call them. See Design-022.
/// </summary>
public sealed class CopilotAgent(
    IOptions<SettingsOptions> settingsOptions,
    IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions> jsonOptions,
    OpenAIClient openAiClient,
    IMongoClient mongoClient,
    ByokChatClient byokClient,
    GraphRAGToolkit graphRAG,
    KnowledgeGraphQueryService kgService,
    OpenAiStatusService aiStatus,
    ILoggerFactory loggerFactory,
    IHttpContextAccessor httpContextAccessor,
    [FromKeyedServices("mongodb-mcp")] McpClient? mcpClient = null
)
{
    /// <summary>Model round trips the tool loop allows per turn (<c>MaximumIterationsPerRequest</c>), shared with the tool-call budget.</summary>
    const int MaxToolLoopIterations = 8;

    public AIAgent Build()
    {
        var settings = settingsOptions.Value;
        // Shared JsonSerializerOptions with AGUI hosting — see AskAIAgent.Build for the
        // full rationale and the canonical pattern from the backend-tool-rendering docs.
        var serializerOptions = jsonOptions.Value.SerializerOptions;

        var pagesCollection = mongoClient.GetDatabase(settings.DatabaseName).GetCollection<BsonDocument>(Collections.Pages);
        var wikiSearchProvider = new StarWarsWikiSearchProvider(pagesCollection, loggerFactory);

        // Spec 046 FR-3: analytics and keyword tools default their continuity from the site filter too.
        var filterContext = new HttpToolFilterContext(httpContextAccessor);
        var kgAnalytics = new KGAnalyticsToolkit(kgService, mongoClient, settings.DatabaseName, filterContext);

        // Spec 046 FR-5: the consolidated 11-tool server surface (was 30), assembled in
        // AgentToolCatalog.BuildCopilotTools so the unit tests measure exactly what ships.
        var tools = AgentToolCatalog.BuildCopilotTools(graphRAG, kgAnalytics, wikiSearchProvider, serializerOptions, filterContext);
        // Spec 046 FR-2: off unless Settings.AgentMongoReadToolsEnabled, and then only through the
        // collection-allowlist guard (database injected server-side). See ADR-014.
        AgentToolCatalog.AddMcpReadTools(tools, mcpClient, settings, loggerFactory.CreateLogger("AgentMongoReadTools"));

        // Spec 046 FR-6: short core prompt + per-intent playbooks (see AskAIAgent.Build).
        var playbookMode = AgentPlaybooks.ParseMode(settings.CopilotPlaybookMode, AgentPlaybookMode.Inline);
        var instructions = AgentPrompts.Build(AgentPlaybooks.Copilot, playbookMode);
        var skills = playbookMode == AgentPlaybookMode.Skills ? AgentPlaybooks.CreateSkillsProvider(AgentPlaybooks.Copilot, loggerFactory) : null;

        // Lower iteration cap than AskAI — the copilot's job is concise prose answers,
        // not a multi-step render workflow. If it can't answer in 8 iterations, the
        // user is better served by the full /ask page.
        // Spec 046 FR-1 / ADR-014: one policy object shared by the chat-client guardrail and the agent hooks.
        var guardrails = AgentGuardrailOptions.Copilot;
        var guardrailsLogger = loggerFactory.CreateLogger("AgentGuardrails");

        var chatClient = new ChatClientBuilder(byokClient)
            // Hide the skill tools no playbook uses (resources / scripts) before the tool loop sees them.
            .UseAgentPlaybookTools()
            .UseFunctionInvocation(configure: c =>
            {
                c.MaximumIterationsPerRequest = MaxToolLoopIterations;
                c.AllowConcurrentInvocation = true;
            })
            // Spec 046 FR-1 / ADR-014: output guardrail directly below the tool loop, so it sees each model
            // iteration — scrubs leaked tool-call syntax (one bounded retry), verifies links
            // against this turn's tool results.
            .UseOutputGuardrails(guardrails, guardrailsLogger)
            // Per-request reasoning effort (ADR-012): Settings.CopilotReasoningEffort by default, raised by a
            // "Think harder" [EFFORT: x] tag only for authenticated/BYOK requests, clamped to
            // Settings.MaxRequestReasoningEffort. Inside FIC so every tool-loop iteration gets it.
            .Use(inner => new ReasoningEffortChatClient(inner, settings.CopilotReasoningEffort, httpContextAccessor, settings.MaxRequestReasoningEffort))
            // Explicit service tier (ADR-012 amendment): Standard, not the project default (Priority).
            .Use(inner => new ServiceTierChatClient(inner, settings.OpenAiServiceTier))
            .UseOpenTelemetry(configure: t => t.EnableSensitiveData = true)
            .Build();

        var classifierClient = AgentToolCatalog.CreateClassifier(openAiClient, settings);

        var guardrailLogger = loggerFactory.CreateLogger("StarWarsTopicGuardrail");
        var budgetLogger = loggerFactory.CreateLogger("CopilotToolCallBudget");

        var agentOptions = new ChatClientAgentOptions
        {
            ChatOptions = new ChatOptions { Instructions = instructions, Tools = tools },
            UseProvidedChatClientAsIs = true,
            AIContextProviders = skills is null ? null : [skills],
        };

        // Frontend (page-control) tools need no special handling here: since AGUI hosting
        // 1.28 (AGUI.Server 1.0.1), MapAGUIServer wraps each client tool in an
        // ApprovalRequiredAIFunction so FIC invokes sibling server tools in the same
        // iteration and surfaces the client call to the browser as a tool call, then maps
        // the browser's result back on the next POST. This replaced our former
        // ClientToolBridgeMiddleware. Regression guard: AguiWireContractTests
        // (MixedServerAndClientToolCalls_SameIteration_AllCallsPaired).
        return chatClient
            .AsAIAgent(agentOptions)
            .AsBuilder()
            // Spec 046 FR-1 / ADR-014: pre/post hooks. Registered BEFORE the budget so its run middleware
            // is outermost (opens the turn) and its tool hook runs inside the budget's count.
            .UseAgentGuardrails(guardrails, guardrailsLogger)
            // iterationLimit: a model stepping one call at a time reaches the loop's step cap before the
            // call budget; the budget then refuses data calls one step early so the last step answers.
            .UseToolCallBudget(softWarnAt: 6, hardLimit: 10, logger: budgetLogger, iterationLimit: MaxToolLoopIterations)
            .UseStarWarsTopicGuardrail(classifierClient, aiStatus, guardrailLogger)
            .Build();
    }

    /// <summary>
    /// The Copilot's core system prompt (no playbooks). It shares its grounding, continuity,
    /// tool-selection and working rules with the Ask agent — see <see cref="AgentPrompts"/>.
    /// </summary>
    public static string Instructions => AgentPrompts.Copilot;
}
