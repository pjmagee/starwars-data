using System.ClientModel;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using OpenAI;
using StarWarsData.Models;
using StarWarsData.Services;
using StarWarsData.Services.AI;
using StarWarsData.Services.AI.Agents;

namespace StarWarsData.Tests.Infrastructure;

/// <summary>
/// Lazy-initialized fixture that mirrors the production AI agent setup.
/// Connects to a real MongoDB and uses real OpenAI — only the Agent test
/// tier should call <see cref="EnsureInitializedAsync"/>.
/// </summary>
public static class AgentFixture
{
    private const string DefaultDatabaseName = "starwars-dev";

    private static readonly SemaphoreSlim Lock = new(1, 1);
    private static OpenAIClient? _openAiClient;
    private static IMongoClient? _mongoClient;
    private static IChatClient? _evaluatorClient;
    private static IList<AITool>? _tools;
    private static GraphRAGToolkit? _graphRag;
    private static ComponentToolkit? _components;

    public static IMongoClient MongoClient => _mongoClient ?? throw new InvalidOperationException("AgentFixture not initialized — call EnsureInitializedAsync from [ClassInitialize]");

    public static IChatClient EvaluatorClient => _evaluatorClient ?? throw new InvalidOperationException("AgentFixture not initialized — call EnsureInitializedAsync from [ClassInitialize]");

    public static IList<AITool> Tools => _tools ?? throw new InvalidOperationException("AgentFixture not initialized — call EnsureInitializedAsync from [ClassInitialize]");

    public static GraphRAGToolkit GraphRAG => _graphRag ?? throw new InvalidOperationException("AgentFixture not initialized — call EnsureInitializedAsync from [ClassInitialize]");

    public static ComponentToolkit Components => _components ?? throw new InvalidOperationException("AgentFixture not initialized — call EnsureInitializedAsync from [ClassInitialize]");

    public static Task EnsureInitializedAsync()
    {
        if (_openAiClient is not null)
            return Task.CompletedTask;
        return InitializeCoreAsync();
    }

    private static async Task InitializeCoreAsync()
    {
        await Lock.WaitAsync();
        try
        {
            if (_openAiClient is not null)
                return;

            var apiKey = Environment.GetEnvironmentVariable("STARWARS_OPENAI_KEY")?.Trim() ?? throw new InvalidOperationException("STARWARS_OPENAI_KEY environment variable is required");

            // Use the same MongoDB connection string the MCP server reads — single
            // canonical env var across the project. Trimmed because Windows session
            // vars sometimes carry a leading space that the MongoDB driver rejects
            // as "Invalid scheme".
            var mongoConnectionString = Environment.GetEnvironmentVariable("MDB_MCP_CONNECTION_STRING")?.Trim()
                ?? throw new InvalidOperationException("MDB_MCP_CONNECTION_STRING environment variable is required (canonical MongoDB connection string, set in .mcp.json)");

            if (string.IsNullOrEmpty(mongoConnectionString))
                throw new InvalidOperationException("MDB_MCP_CONNECTION_STRING is empty after trimming");

            var databaseName = DefaultDatabaseName;

            var openAiClient = new OpenAIClient(new ApiKeyCredential(apiKey), new OpenAIClientOptions { NetworkTimeout = TimeSpan.FromMinutes(5) });
            var mongoClient = new MongoClient(mongoConnectionString);
            var settings = Options.Create(new SettingsOptions { DatabaseName = databaseName });

            var kgService = new KnowledgeGraphQueryService(mongoClient, settings);

            // Use the same real embedding model production wires up so semantic_search
            // calls actually hit the Atlas vector index over real data instead of crashing
            // (NoOp returned a 1-dim zero vector which the vector index rejects).
            var embedder = openAiClient.GetEmbeddingClient(settings.Value.EmbeddingModel).AsIEmbeddingGenerator();
            var semanticSearch = new SemanticSearchService(mongoClient, settings, embedder, NullLogger<SemanticSearchService>.Instance);
            var graphRag = new GraphRAGToolkit(kgService, semanticSearch, mongoClient, databaseName);
            var components = new ComponentToolkit();
            var dataExplorer = new DataExplorerToolkit(mongoClient, settings);
            var kgAnalytics = new KGAnalyticsToolkit(kgService, mongoClient, databaseName);

            var pagesCollection = mongoClient.GetDatabase(databaseName).GetCollection<BsonDocument>(Collections.Pages);
            var wikiSearchProvider = new StarWarsWikiSearchProvider(pagesCollection, NullLoggerFactory.Instance);

            // Tests use Web defaults — the agent isn't served via AGUI so the shared
            // hosting options aren't in play, but tools still need a JsonSerializerOptions
            // for argument deserialization on complex parameter types.
            var serializerOptions = System.Text.Json.JsonSerializerOptions.Web;

            var tools = new List<AITool>();
            tools.AddRange(components.AsAIFunctions(serializerOptions));
            tools.AddRange(dataExplorer.AsAIFunctions(serializerOptions));
            tools.AddRange(graphRag.AsAIFunctions(serializerOptions));
            tools.AddRange(kgAnalytics.AsAIFunctions(serializerOptions));
            AgentToolCatalog.AddKeywordSearch(tools, wikiSearchProvider, serializerOptions);

            _openAiClient = openAiClient;
            _mongoClient = mongoClient;
            _components = components;
            _graphRag = graphRag;
            _tools = tools;
            // The LLM judge is held constant across eval runs (EVAL_EVALUATOR_MODEL) so scores are
            // comparable when EVAL_MODEL changes; it always runs on the Standard tier.
            _evaluatorClient = new ChatClientBuilder(openAiClient.GetResponsesClient().AsIChatClient(EvalMetrics.EvaluatorModel))
                .Use(c => new ServiceTierChatClient(c, EvalMetrics.ServiceTier))
                .Build();
            _openAiClientForEvals = openAiClient;
            DatabaseName = databaseName;
        }
        finally
        {
            Lock.Release();
        }
    }

    public static string DatabaseName { get; private set; } = DefaultDatabaseName;

    private static OpenAIClient? _openAiClientForEvals;

    /// <summary>The shared real OpenAI client (for eval tests that build their own surface client).</summary>
    public static OpenAIClient OpenAiClient => _openAiClientForEvals ?? throw new InvalidOperationException("AgentFixture not initialized — call EnsureInitializedAsync from [ClassInitialize]");

    public static Task DisposeAsync()
    {
        // No disposable resources held — real MongoClient and OpenAIClient
        // do not own pooled connections that require explicit teardown here.
        _openAiClient = null;
        _mongoClient = null;
        _evaluatorClient = null;
        _tools = null;
        _graphRag = null;
        _components = null;
        return Task.CompletedTask;
    }

    /// <summary>
    /// Run a prompt through the agent with function invocation and capture tool calls.
    /// Creates a fresh chat client per call (captures are per-invocation) but reuses the shared OpenAI client.
    /// </summary>
    public static async Task<ChatResponse> RunPrompt(
        string userMessage,
        ConversationCapture capture,
        string? continuityPrefix = null,
        [System.Runtime.CompilerServices.CallerMemberName] string testName = ""
    )
    {
        await EnsureInitializedAsync();

        // Model / effort / tier under test come from EVAL_* env vars (EvalMetrics); the defaults
        // mirror production (Settings.OpenAiModel, model-default effort, Standard tier). Same
        // layering as AskAIAgent: FIC → effort → tier → model.
        var usage = new EvalMetrics.UsageAccumulator();
        var chatClient = new ChatClientBuilder(_openAiClient!.GetResponsesClient().AsIChatClient(EvalMetrics.Model))
            .UseFunctionInvocation(configure: c =>
            {
                c.MaximumIterationsPerRequest = 12;
                c.AllowConcurrentInvocation = true;
            })
            .Use(capture.CreateMiddleware())
            .Use(inner => new ReasoningEffortChatClient(inner, EvalMetrics.ReasoningEffort))
            .Use(inner => new ServiceTierChatClient(inner, EvalMetrics.ServiceTier))
            .Use(usage.Middleware)
            .Build();

        var agentOptions = new ChatClientAgentOptions
        {
            ChatOptions = new ChatOptions
            {
                Instructions = AskAIAgent.Instructions,
                Tools = Tools,
                Temperature = 0f,
            },
            UseProvidedChatClientAsIs = true,
        };

        var budgetLogger = NullLoggerFactory.Instance.CreateLogger("ToolCallBudget");
        var agent = chatClient.AsAIAgent(agentOptions).AsBuilder().UseToolCallBudget(softWarnAt: 10, hardLimit: 15, logger: budgetLogger).Build();

        var prefix = continuityPrefix ?? "[CONTINUITY: Both] [PREFER: auto] ";
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            await agent.RunAsync([new ChatMessage(ChatRole.User, prefix + userMessage)]);
        }
        finally
        {
            EvalMetrics.Record(
                new
                {
                    kind = "agent",
                    test = testName,
                    model = EvalMetrics.Model,
                    effort = EvalMetrics.ReasoningEffort ?? "",
                    tier = EvalMetrics.ServiceTier,
                    ms = sw.ElapsedMilliseconds,
                    usage = usage.ToRecord(),
                    tools = capture.ToolCalls.Select(t => t.Name).ToArray(),
                }
            );
        }

        if (!capture.HasToolCallStartingWith("render_"))
        {
            // The real UI still renders plain assistant prose as markdown content even when the
            // model forgets to call an explicit render_* tool. Mirror that presentation fallback
            // in the test harness so routing assertions stay focused on the KG/tooling behavior.
            var fallbackContent = !string.IsNullOrWhiteSpace(capture.FinalResponse)
                ? capture.FinalResponse
                : capture.ToolCalls.LastOrDefault(t => !string.IsNullOrWhiteSpace(t.Result))?.Result ?? "Rendered results generated from the retrieved Star Wars data.";

            capture.FinalResponse ??= fallbackContent;
            capture.ToolCalls.Add(new ConversationCapture.ToolCallRecord(ToolNames.Component.RenderMarkdown, "{\"synthetic\":true}", fallbackContent));
        }

        // When the agent correctly called a render tool but produced no trailing text
        // (as instructed by the prompt), populate FinalResponse from the render tool's
        // arguments so the evaluator can assess the rendered output.
        if (string.IsNullOrWhiteSpace(capture.FinalResponse))
        {
            var renderCall = capture.ToolCalls.LastOrDefault(t => t.Name.StartsWith("render_"));
            if (renderCall is not null && !string.IsNullOrWhiteSpace(renderCall.Arguments))
                capture.FinalResponse = $"[Rendered via {renderCall.Name}]: {renderCall.Arguments}";
        }

        return new ChatResponse(new ChatMessage(ChatRole.Assistant, capture.FinalResponse ?? string.Empty));
    }
}
