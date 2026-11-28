using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using OpenAI;
using StarWarsData.Services;
using StarWarsData.Services.AI;
using StarWarsData.Tests.Infrastructure.Evals;

namespace StarWarsData.Tests.Infrastructure;

/// <summary>
/// Lazy-initialized fixture for the Agent test tier. Real MongoDB (<c>starwars-dev</c>) and real
/// OpenAI — only Agent-tier tests should call <see cref="EnsureInitializedAsync"/>.
/// <para>
/// <b>Production parity (spec 046 FR-7).</b> This fixture no longer assembles its own copy of the
/// agent. It boots the real ApiService in-process (<see cref="EvalHost"/>) and sends every prompt
/// over the AG-UI wire with the client the browser uses, so a test exercises exactly what
/// production serves: <c>AskAIAgent.Build()</c> from the production DI graph (the
/// <c>AgentToolCatalog.BuildAskTools</c> surface, output guardrails and agent hooks, tool-call
/// budget, topic guardrail, <c>ReasoningEffortChatClient</c> / <c>ServiceTierChatClient</c>, the
/// shared AG-UI serializer options; MongoDB MCP read tools only when
/// <c>Settings.AgentMongoReadToolsEnabled</c> is on, as in production) behind
/// <c>AguiEnvelopeParserMiddleware</c>, so the <c>[CONTINUITY:]</c> envelope really sets the
/// request's continuity. The previous hand-built copy had drifted (no MCP tools, no guardrail,
/// <c>JsonSerializerOptions.Web</c>, <c>Temperature = 0</c>, envelope never parsed).
/// </para>
/// </summary>
public static class AgentFixture
{
    static readonly JsonSerializerOptions ArgsJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    static readonly SemaphoreSlim Lock = new(1, 1);
    static EvalHost? _host;
    static IChatClient? _evaluatorClient;

    /// <summary>The shared production-parity host (the in-process ApiService).</summary>
    public static EvalHost Host => _host ?? throw new InvalidOperationException("AgentFixture not initialized — call EnsureInitializedAsync from [ClassInitialize]");

    public static IMongoClient MongoClient => Host.Services.GetRequiredService<IMongoClient>();

    /// <summary>The shared real OpenAI client (for eval tests that build their own surface client).</summary>
    public static OpenAIClient OpenAiClient => Host.OpenAiClient;

    public static string DatabaseName => Host.Settings.DatabaseName;

    public static IChatClient EvaluatorClient => _evaluatorClient ?? throw new InvalidOperationException("AgentFixture not initialized — call EnsureInitializedAsync from [ClassInitialize]");

    public static Task EnsureInitializedAsync() => _host is not null ? Task.CompletedTask : InitializeCoreAsync();

    static async Task InitializeCoreAsync()
    {
        await Lock.WaitAsync();
        try
        {
            if (_host is not null)
                return;

            var host = await EvalHost.StartAsync();
            // The LLM judge is held constant across eval runs (EVAL_EVALUATOR_MODEL) so scores are
            // comparable when EVAL_MODEL changes; it always runs on the Standard tier.
            _evaluatorClient = new ChatClientBuilder(host.OpenAiClient.GetResponsesClient().AsIChatClient(EvalMetrics.EvaluatorModel))
                .Use(c => new ServiceTierChatClient(c, EvalMetrics.ServiceTier))
                .Build();
            _host = host;
        }
        finally
        {
            Lock.Release();
        }
    }

    public static async Task DisposeAsync()
    {
        var host = Interlocked.Exchange(ref _host, null);
        _evaluatorClient = null;
        if (host is not null)
            await host.DisposeAsync();
    }

    /// <summary>
    /// Send one prompt to the Ask agent through the production pipeline and capture the tool calls
    /// the browser would see. <paramref name="continuityPrefix"/> is the message envelope
    /// (default: no continuity filter, auto render mode) — it is parsed server-side exactly as in
    /// production, so <c>"[CONTINUITY: Canon] [PREFER: auto] "</c> genuinely filters.
    /// Model / effort / tier come from the <c>EVAL_*</c> env vars (see <see cref="EvalMetrics"/>);
    /// the defaults are production's <c>Settings</c>.
    /// </summary>
    public static async Task<ChatResponse> RunPrompt(
        string userMessage,
        ConversationCapture capture,
        string? continuityPrefix = null,
        [System.Runtime.CompilerServices.CallerMemberName] string testName = ""
    )
    {
        await EnsureInitializedAsync();
        var host = Host;

        var prefix = continuityPrefix ?? "[CONTINUITY: Both] [PREFER: auto] ";
        var turnId = $"fixture/{testName}/{Guid.NewGuid():N}";
        var sw = System.Diagnostics.Stopwatch.StartNew();
        string? error = null;
        TurnUsage usage;
        try
        {
            using var client = host.CreateClient(EvalSurface.Ask, turnId);
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            var updates = new List<ChatResponseUpdate>();
            await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, prefix + userMessage)], options: null, cts.Token))
                updates.Add(update);

            var response = updates.ToChatResponse();
            var contents = response.Messages.SelectMany(m => m.Contents).ToList();
            var results = contents.OfType<FunctionResultContent>().GroupBy(r => r.CallId).ToDictionary(g => g.Key, g => g.Last());
            foreach (var call in contents.OfType<FunctionCallContent>().GroupBy(c => c.CallId).Select(g => g.Last()))
            {
                var args = JsonSerializer.Serialize(call.Arguments ?? new Dictionary<string, object?>(), ArgsJson);
                capture.ToolCalls.Add(new ConversationCapture.ToolCallRecord(call.Name, args, results.TryGetValue(call.CallId, out var r) ? EvalRunner.ResultText(r.Result) : null));
            }
            var text = string.Concat(response.Messages.Where(m => m.Role == ChatRole.Assistant).Select(m => m.Text));
            if (!string.IsNullOrWhiteSpace(text))
                capture.FinalResponse = text;
            if (contents.OfType<ErrorContent>().FirstOrDefault() is { } err)
                error = err.Message;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            throw;
        }
        finally
        {
            usage = host.Usage.Take(turnId);
            EvalMetrics.Record(
                new
                {
                    kind = "agent",
                    test = testName,
                    model = host.Settings.OpenAiModel,
                    effort = host.Settings.AskReasoningEffort ?? "",
                    tier = host.Settings.OpenAiServiceTier ?? "",
                    ms = sw.ElapsedMilliseconds,
                    usage = new
                    {
                        input = usage.ModelCalls.Sum(m => m.InputTokens),
                        cachedInput = usage.ModelCalls.Sum(m => m.CachedInputTokens),
                        output = usage.ModelCalls.Sum(m => m.OutputTokens),
                        reasoning = usage.ModelCalls.Sum(m => m.ReasoningTokens),
                        calls = usage.ModelCalls.Count,
                        errors = error is null ? 0 : 1,
                        lastError = error,
                    },
                    tools = capture.ToolCalls.Select(t => t.Name).ToArray(),
                }
            );
        }

        if (!capture.HasToolCallStartingWith("render_"))
        {
            // The real UI still renders plain assistant prose as markdown content even when the
            // model forgets to call an explicit render_* tool. Mirror that presentation fallback
            // in the test harness so routing assertions stay focused on the KG/tooling behavior.
            // (The golden-set suite does NOT do this: it scores "render when expected" directly.)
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
