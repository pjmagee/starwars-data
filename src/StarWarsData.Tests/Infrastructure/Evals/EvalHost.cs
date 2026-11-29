using System.Diagnostics;
using AGUI.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using MongoDB.Driver;
using OpenAI;
using StarWarsData.Models;
using StarWarsData.Models.Entities;
using StarWarsData.Services.AI.Guardrails;
using StarWarsData.Services.Chat.CopilotTraces;

namespace StarWarsData.Tests.Infrastructure.Evals;

/// <summary>The two AG-UI chat surfaces the ApiService serves.</summary>
public enum EvalSurface
{
    /// <summary><c>/kernel/stream</c> — the <c>/ask</c> page (AskAIAgent).</summary>
    Ask,

    /// <summary><c>/copilot/stream</c> — the SP-4 sidebar (CopilotAgent).</summary>
    Copilot,
}

/// <summary>
/// Production-parity eval host (spec 046 FR-7). Boots the <b>real</b> ApiService <c>Program</c>
/// in-process (<see cref="WebApplicationFactory{TEntryPoint}"/> + TestServer) so the agents under
/// test are the ones production serves: <c>AskAIAgent.Build()</c> / <c>CopilotAgent.Build()</c>
/// resolved from the production DI graph, behind the production middleware pipeline
/// (<c>AguiEnvelopeParserMiddleware</c>, rate-limit/BYOK middleware, <c>MapAGUIServer</c> with the
/// shared AG-UI <c>JsonOptions</c>). Nothing about the agent is re-declared here — a change another
/// track makes to toolkits, middleware, guardrails or prompts is picked up automatically.
/// <para>
/// Turns are driven with the same client the browser uses (<see cref="AGUIChatClient"/> over the
/// AG-UI SSE wire), so multi-turn history and frontend-tool round-trips serialise exactly as in
/// production.
/// </para>
/// <para>
/// The only deltas from production are configuration, listed in <see cref="ParityNotes"/> and
/// written into every report: dev database (never prod — Principle II), an effectively unlimited
/// rate limit and optional <c>EVAL_*</c> model/effort/tier overrides. The MongoDB MCP read tools
/// follow <c>Settings.AgentMongoReadToolsEnabled</c> exactly as in production (off by default,
/// ADR-014); <c>EVAL_MONGO_READ_TOOLS=1</c> turns the guarded tools on for a run.
/// </para>
/// </summary>
public sealed class EvalHost : IAsyncDisposable
{
    public const string TurnHeader = "X-Eval-Turn";
    const string DefaultDatabaseName = "starwars-dev";

    readonly WebApplicationFactory<Program> _factory;
    readonly McpSidecar? _mcp;

    EvalHost(WebApplicationFactory<Program> factory, McpSidecar? mcp, SettingsOptions settings, List<string> parityNotes, bool mcpEnabled)
    {
        _factory = factory;
        _mcp = mcp;
        Settings = settings;
        ParityNotes = parityNotes;
        McpEnabled = mcpEnabled;
    }

    /// <summary>The effective <c>Settings</c> the in-process ApiService is running with.</summary>
    public SettingsOptions Settings { get; }

    /// <summary>Known configuration differences from a production deployment (reported with every run).</summary>
    public IReadOnlyList<string> ParityNotes { get; }

    /// <summary>
    /// True when the (guarded) MongoDB MCP read tools are registered on the agents: the sidecar is
    /// connected AND <c>Settings.AgentMongoReadToolsEnabled</c> is on. False in production by default (ADR-014).
    /// </summary>
    public bool McpEnabled { get; }

    public IServiceProvider Services => _factory.Services;

    public IMongoDatabase Database => Services.GetRequiredService<IMongoClient>().GetDatabase(Settings.DatabaseName);

    public OpenAIClient OpenAiClient => Services.GetRequiredService<OpenAIClient>();

    public UsageCollector Usage { get; } = UsageCollector.Shared;

    /// <summary>Copilot traces produced by the production middleware during this host's lifetime (kept in memory).</summary>
    public InMemoryCopilotTraceSink CopilotTraces { get; private init; } = new();

    public static async Task<EvalHost> StartAsync(CancellationToken ct = default)
    {
        var apiKey = Env("STARWARS_OPENAI_KEY") ?? throw new InvalidOperationException("STARWARS_OPENAI_KEY environment variable is required");
        var mongo = Env("MDB_MCP_CONNECTION_STRING") ?? throw new InvalidOperationException("MDB_MCP_CONNECTION_STRING environment variable is required");
        var database = Env("EVAL_DATABASE") ?? DefaultDatabaseName;
        // Principle II: dev tooling never touches production. Refuse rather than trust the env.
        if (database.Contains("prod", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Refusing to run evals against '{database}' (Principle II: never use starwars-prod from dev tooling).");

        var notes = new List<string>
        {
            $"database={database} (dev; production uses starwars-prod)",
            "rate limit raised to effectively unlimited (production: 6 anonymous / 10 authenticated per 30 min)",
            "Copilot traces are captured in memory, not written to chat.copilot_traces (evals never write to the database)",
        };

        // MongoDB MCP sidecar — production runs mongodb/mongodb-mcp-server (read-only, HTTP transport).
        McpSidecar? sidecar = null;
        string? mcpUrl = null;
        switch (Env("EVAL_MCP")?.ToLowerInvariant())
        {
            case "off":
                notes.Add("MongoDB MCP sidecar not started (EVAL_MCP=off) — production starts it, but registers no MCP tool on either agent by default (ADR-014)");
                break;
            case { } url when url.StartsWith("http", StringComparison.Ordinal):
                mcpUrl = url;
                break;
            default:
                try
                {
                    sidecar = await McpSidecar.StartAsync(mongo, ct);
                    mcpUrl = sidecar.Url;
                    notes.Add("MongoDB MCP sidecar started via `npx mongodb-mcp-server` (production: mongodb/mongodb-mcp-server container, same server, MDB_MCP_READ_ONLY=true)");
                }
                catch (Exception ex) when (Env("EVAL_REQUIRE_MCP") is null)
                {
                    notes.Add($"MongoDB MCP tools MISSING — sidecar failed to start ({ex.GetType().Name}: {ex.Message}). Set EVAL_MCP=<url> or fix npx; EVAL_REQUIRE_MCP=1 makes this fatal.");
                }
                break;
        }

        var overrides = new Dictionary<string, string?>
        {
            ["ConnectionStrings:mongodb"] = mongo,
            ["Settings:OpenAiKey"] = apiKey,
            ["Settings:DatabaseName"] = database,
            ["Settings:RateLimitAnonymous"] = "1000000",
            ["Settings:RateLimitAuthenticated"] = "1000000",
            ["Settings:OpenAiServiceTier"] = EvalMetrics.ServiceTier,
            ["MCP_MONGODB_URL"] = mcpUrl,
        };
        // ADR-014: the MongoDB MCP read tools are off by default in production. Opt in to measure
        // the guarded tools (find / aggregate / count behind the collection allowlist).
        if (Env("EVAL_MONGO_READ_TOOLS") is "1" or "true" or "on")
        {
            overrides["Settings:AgentMongoReadToolsEnabled"] = "true";
            notes.Add("EVAL_MONGO_READ_TOOLS=1 overrides Settings.AgentMongoReadToolsEnabled (production default: false)");
        }
        // Spec 046 FR-6: how each agent gets its playbooks. EVAL_PLAYBOOKS sets both agents;
        // EVAL_ASK_PLAYBOOKS / EVAL_COPILOT_PLAYBOOKS set one. Values: skills | inline | off.
        var defaults = new SettingsOptions();
        foreach (
            var (variable, setting, productionDefault) in new[]
            {
                ("EVAL_ASK_PLAYBOOKS", "AskPlaybookMode", defaults.AskPlaybookMode),
                ("EVAL_COPILOT_PLAYBOOKS", "CopilotPlaybookMode", defaults.CopilotPlaybookMode),
            }
        )
        {
            if ((Env(variable) ?? Env("EVAL_PLAYBOOKS")) is not { } mode)
                continue;
            overrides[$"Settings:{setting}"] = mode;
            if (!mode.Equals(productionDefault, StringComparison.OrdinalIgnoreCase))
                notes.Add($"{(Env(variable) is null ? "EVAL_PLAYBOOKS" : variable)}={mode} overrides Settings.{setting} (production default: {productionDefault})");
        }
        // Spec 048 research prototype: EVAL_ONTOLOGY = Off | Card | Paths | CardAndPaths.
        if (Env("EVAL_ONTOLOGY") is { } ontologyMode)
        {
            overrides["Settings:AgentOntologyMode"] = ontologyMode;
            if (!ontologyMode.Equals(defaults.AgentOntologyMode, StringComparison.OrdinalIgnoreCase))
                notes.Add($"EVAL_ONTOLOGY={ontologyMode} overrides Settings.AgentOntologyMode (production default: {defaults.AgentOntologyMode})");
        }
        if (Env("EVAL_MODEL") is { } model)
        {
            overrides["Settings:OpenAiModel"] = model;
            notes.Add($"EVAL_MODEL={model} overrides Settings.OpenAiModel");
        }
        if (Env("EVAL_REASONING_EFFORT") is { } effort)
        {
            var value = effort == "default" ? "" : effort;
            overrides["Settings:AskReasoningEffort"] = value;
            overrides["Settings:CopilotReasoningEffort"] = value;
            notes.Add($"EVAL_REASONING_EFFORT={effort} overrides Settings.AskReasoningEffort / CopilotReasoningEffort");
        }
        if (EvalMetrics.ServiceTier != new SettingsOptions().OpenAiServiceTier)
            notes.Add($"EVAL_SERVICE_TIER={EvalMetrics.ServiceTier} overrides Settings.OpenAiServiceTier");

        UsageCollector.Shared.EnsureListening();
        var traces = new InMemoryCopilotTraceSink();

        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            // Not "Development": no user-secrets, no appsettings.Development.json — the app sees
            // production defaults plus exactly the overrides above. UseSetting reaches Program as
            // command-line configuration, so eager reads (Aspire AddMongoDBClient) see it too.
            b.UseEnvironment("Eval");
            foreach (var (k, v) in overrides)
                if (v is not null)
                    b.UseSetting(k, v);
            // appsettings.json sets Default=Information; command-line config (UseSetting) outranks it.
            b.UseSetting("Logging:LogLevel:Default", Env("EVAL_VERBOSE") is null ? "Warning" : "Information");
            b.ConfigureTestServices(s =>
            {
                s.AddSingleton<IStartupFilter, TurnScopeStartupFilter>();
                // Evals stay read-only against the database: Copilot traces (spec 046) are still
                // produced by the real middleware but land in memory instead of chat.copilot_traces.
                s.RemoveAll<ICopilotTraceSink>();
                s.AddSingleton(traces);
                s.AddSingleton<ICopilotTraceSink>(traces);
            });
        });

        try
        {
            // Forces Program to run and both agents to build (keyed singletons are resolved at Map time).
            _ = factory.Server;
            var settings = factory.Services.GetRequiredService<IOptions<SettingsOptions>>().Value;
            if (settings.DatabaseName != database)
                throw new InvalidOperationException($"Eval host resolved DatabaseName '{settings.DatabaseName}', expected '{database}'.");
            var mcpConnected = mcpUrl is not null && factory.Services.GetKeyedService<ModelContextProtocol.Client.McpClient?>("mongodb-mcp") is not null;
            if (mcpUrl is not null && !mcpConnected)
                notes.Add("MongoDB MCP sidecar unreachable — ApiService could not connect to it");
            // Connected is not registered: AgentToolCatalog.AddMcpReadTools only adds the (guarded)
            // tools when Settings.AgentMongoReadToolsEnabled is on (ADR-014; off in production).
            var mcpEnabled = mcpConnected && settings.AgentMongoReadToolsEnabled;
            if (settings.AgentMongoReadToolsEnabled && !mcpConnected)
                notes.Add("MongoDB MCP read tools MISSING — Settings.AgentMongoReadToolsEnabled is on but no sidecar is connected");
            else if (!settings.AgentMongoReadToolsEnabled)
                notes.Add("MongoDB MCP read tools not registered — Settings.AgentMongoReadToolsEnabled=false, the production default (ADR-014)");
            return new EvalHost(factory, sidecar, settings, notes, mcpEnabled) { CopilotTraces = traces };
        }
        catch
        {
            await factory.DisposeAsync();
            if (sidecar is not null)
                await sidecar.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// A fresh AG-UI client for one conversation turn, tagged with <paramref name="turnId"/> so
    /// server-side token usage can be attributed (<see cref="UsageCollector"/>). Mirrors the
    /// Frontend: Ask uses the bare <see cref="AGUIChatClient"/>; Copilot wraps it with
    /// <c>UseFunctionInvocation()</c> so page-control tools execute client-side and post back.
    /// </summary>
    public IChatClient CreateClient(EvalSurface surface, string turnId, string? userId = null)
    {
        var http = _factory.CreateDefaultClient(new TurnHeaderHandler(turnId, userId));
        http.Timeout = Timeout.InfiniteTimeSpan; // SSE; the runner owns cancellation
        IChatClient client = new AGUIChatClient(new AGUIChatClientOptions(http, surface == EvalSurface.Ask ? "kernel/stream" : "copilot/stream"));
        return surface == EvalSurface.Copilot ? client.AsBuilder().UseFunctionInvocation().Build() : client;
    }

    public async ValueTask DisposeAsync()
    {
        await _factory.DisposeAsync();
        if (_mcp is not null)
            await _mcp.DisposeAsync();
    }

    static string? Env(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v.Trim() : null;

    sealed class TurnHeaderHandler(string turnId, string? userId) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.Headers.TryAddWithoutValidation(TurnHeader, turnId);
            if (userId is not null)
                request.Headers.TryAddWithoutValidation("X-User-Id", userId);
            return base.SendAsync(request, cancellationToken);
        }
    }

    /// <summary>
    /// Outermost middleware: opens an <c>eval.turn</c> activity carrying the turn id so every
    /// model-call / tool activity started while serving the request has it as an ancestor.
    /// Observes only — it never touches the request or response.
    /// </summary>
    sealed class TurnScopeStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) =>
            app =>
            {
                app.Use(
                    async (HttpContext ctx, RequestDelegate nextMiddleware) =>
                    {
                        var turnId = ctx.Request.Headers[TurnHeader].FirstOrDefault();
                        if (string.IsNullOrEmpty(turnId))
                        {
                            await nextMiddleware(ctx);
                            return;
                        }
                        using var activity = UsageCollector.Source.StartActivity(UsageCollector.TurnActivityName);
                        activity?.SetTag(UsageCollector.TurnTag, turnId);
                        await nextMiddleware(ctx);
                    }
                );
                next(app);
            };
    }
}

/// <summary>
/// Collects per-turn model usage and tool timings from the OpenTelemetry activities the
/// production chat pipeline already emits (<c>.UseOpenTelemetry()</c> in AskAIAgent / CopilotAgent
/// / the classifier). Reading telemetry instead of wrapping the chat client keeps the pipeline
/// under test byte-identical to production.
/// </summary>
public sealed class UsageCollector
{
    public const string TurnActivityName = "eval.turn";
    public const string TurnTag = "eval.turn.id";

    public static readonly ActivitySource Source = new("StarWarsData.Tests.Evals");
    public static readonly UsageCollector Shared = new();

    readonly System.Collections.Concurrent.ConcurrentDictionary<string, TurnUsage> _turns = new();
    ActivityListener? _listener;
    System.Diagnostics.Metrics.MeterListener? _guardrailListener;

    public void EnsureListening()
    {
        if (_listener is not null)
            return;
        lock (this)
        {
            if (_listener is not null)
                return;
            var listener = new ActivityListener
            {
                // M.E.AI chat + tool spans ("Experimental.Microsoft.Extensions.AI"), agent spans, and ours.
                ShouldListenTo = s => s.Name == Source.Name || s.Name.Contains("Extensions.AI", StringComparison.Ordinal) || s.Name.Contains("Agents.AI", StringComparison.Ordinal),
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                ActivityStopped = OnStopped,
            };
            ActivitySource.AddActivityListener(listener);
            _listener = listener;

            // Guardrail interventions (ADR-014) are reported on the starwars.guardrail.events
            // counter. A measurement is recorded synchronously inside the request, so the turn it
            // belongs to is found the same way as for spans: the eval.turn ancestor of Activity.Current.
            var guardrails = new System.Diagnostics.Metrics.MeterListener
            {
                InstrumentPublished = (instrument, l) =>
                {
                    if (instrument.Meter.Name == GuardrailTelemetry.MeterName && instrument.Name == "starwars.guardrail.events")
                        l.EnableMeasurementEvents(instrument);
                },
            };
            guardrails.SetMeasurementEventCallback<long>(OnGuardrailEvent);
            guardrails.Start();
            _guardrailListener = guardrails;
        }
    }

    void OnGuardrailEvent(System.Diagnostics.Metrics.Instrument instrument, long measurement, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state)
    {
        if (TurnIdOf(Activity.Current) is not { } turnId)
            return;
        string? guardrail = null,
            outcome = null;
        foreach (var tag in tags)
        {
            if (tag.Key == "guardrail")
                guardrail = tag.Value as string;
            else if (tag.Key == "outcome")
                outcome = tag.Value as string;
        }
        if (guardrail is null)
            return;
        var usage = Get(turnId);
        var key = $"{guardrail}:{outcome}";
        lock (usage)
            usage.GuardrailEvents[key] = usage.GuardrailEvents.GetValueOrDefault(key) + (int)measurement;
    }

    static string? TurnIdOf(Activity? activity)
    {
        for (var a = activity; a is not null; a = a.Parent)
            if (a.OperationName == TurnActivityName)
                return a.GetTagItem(TurnTag) as string;
        return null;
    }

    public TurnUsage Get(string turnId) => _turns.GetOrAdd(turnId, _ => new TurnUsage());

    public TurnUsage Take(string turnId) => _turns.TryRemove(turnId, out var u) ? u : new TurnUsage();

    void OnStopped(Activity activity)
    {
        if (activity.Source.Name == Source.Name)
            return;
        if (TurnIdOf(activity.Parent) is not { } turnId)
            return;

        var usage = Get(turnId);
        var op = activity.GetTagItem("gen_ai.operation.name") as string;
        if (op == "execute_tool")
        {
            var name = activity.GetTagItem("gen_ai.tool.name") as string ?? activity.DisplayName;
            lock (usage)
                usage.ToolTimings.Add(new ToolTiming(name, (long)activity.Duration.TotalMilliseconds));
            return;
        }

        // Only leaf model calls: FunctionInvokingChatClient's orchestrate_tools span repeats the
        // summed usage of its children and must not be double counted.
        if (op != "chat")
            return;
        var input = AsLong(activity.GetTagItem("gen_ai.usage.input_tokens"));
        var output = AsLong(activity.GetTagItem("gen_ai.usage.output_tokens"));
        if (input is null && output is null)
            return;
        // The agent's own calls run inside the tool loop; anything else on the request path
        // (today: the topic-guardrail classifier) is auxiliary.
        var agent = false;
        for (var a = activity.Parent; a is not null && !agent; a = a.Parent)
            agent = a.GetTagItem("gen_ai.operation.name") as string == "orchestrate_tools" || a.OperationName.StartsWith("orchestrate_tools", StringComparison.Ordinal);
        var call = new ModelCall(
            activity.GetTagItem("gen_ai.response.model") as string ?? activity.GetTagItem("gen_ai.request.model") as string ?? "",
            agent,
            input ?? 0,
            AsLong(activity.GetTagItem("gen_ai.usage.cache_read.input_tokens")) ?? AsLong(activity.GetTagItem("gen_ai.usage.cached_input_tokens")) ?? 0,
            output ?? 0,
            AsLong(activity.GetTagItem("gen_ai.usage.reasoning.output_tokens")) ?? AsLong(activity.GetTagItem("gen_ai.usage.reasoning_tokens")) ?? 0,
            (long)activity.Duration.TotalMilliseconds,
            activity.StartTimeUtc
        );
        lock (usage)
            usage.ModelCalls.Add(call);
    }

    static long? AsLong(object? v) =>
        v switch
        {
            null => null,
            long l => l,
            int i => i,
            string s when long.TryParse(s, out var p) => p,
            _ => null,
        };
}

/// <param name="Agent">True for the agent's own tool-loop calls; false for auxiliary calls (topic classifier).</param>
public sealed record ModelCall(string Model, bool Agent, long InputTokens, long CachedInputTokens, long OutputTokens, long ReasoningTokens, long Ms, DateTime StartedUtc);

public sealed record ToolTiming(string Name, long Ms);

public sealed class TurnUsage
{
    public List<ModelCall> ModelCalls { get; } = [];
    public List<ToolTiming> ToolTimings { get; } = [];

    /// <summary><c>guardrail:outcome</c> → count, from the <c>starwars.guardrail.events</c> counter (ADR-014).</summary>
    public Dictionary<string, int> GuardrailEvents { get; } = [];
}

/// <summary>
/// Runs the MongoDB MCP server the way the AppHost sidecar does (read-only, HTTP transport), as a
/// local <c>npx</c> child process bound to loopback. The connection string is passed through the
/// child's environment, never the command line.
/// </summary>
sealed class McpSidecar : IAsyncDisposable
{
    readonly Process _process;

    McpSidecar(Process process, string url)
    {
        _process = process;
        Url = url;
    }

    public string Url { get; }

    public static async Task<McpSidecar> StartAsync(string connectionString, CancellationToken ct)
    {
        var port = FreePort();
        var psi = new ProcessStartInfo("npx")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in new[] { "-y", "mongodb-mcp-server@latest", "--transport", "http", "--httpHost", "127.0.0.1", "--httpPort", port.ToString() })
            psi.ArgumentList.Add(arg);
        psi.Environment["MDB_MCP_CONNECTION_STRING"] = connectionString;
        psi.Environment["MDB_MCP_READ_ONLY"] = "true";
        psi.Environment["MDB_MCP_TELEMETRY"] = "disabled";
        psi.Environment["DO_NOT_TRACK"] = "1";

        var process = Process.Start(psi) ?? throw new InvalidOperationException("failed to start npx");
        // Drain output so the child never blocks on a full pipe.
        process.OutputDataReceived += (_, _) => { };
        process.ErrorDataReceived += (_, _) => { };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        var url = $"http://127.0.0.1:{port}";
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        var deadline = DateTime.UtcNow.AddSeconds(90);
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (process.HasExited)
                throw new InvalidOperationException($"mongodb-mcp-server exited with code {process.ExitCode} before listening");
            try
            {
                // Any HTTP response (even 4xx for a bare GET) means the listener is up.
                using var _ = await http.GetAsync(url + "/mcp", ct);
                return new McpSidecar(process, url);
            }
            catch (HttpRequestException) { }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested) { }
            await Task.Delay(500, ct);
        }
        Kill(process);
        throw new TimeoutException("mongodb-mcp-server did not start listening within 90s");
    }

    static int FreePort()
    {
        using var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        l.Start();
        return ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
    }

    static void Kill(Process p)
    {
        try
        {
            if (!p.HasExited)
                p.Kill(entireProcessTree: true);
        }
        catch
        {
            // best effort
        }
    }

    public ValueTask DisposeAsync()
    {
        Kill(_process);
        _process.Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>Test double for <see cref="ICopilotTraceSink"/>: keeps traces in memory.</summary>
public sealed class InMemoryCopilotTraceSink : ICopilotTraceSink
{
    readonly System.Collections.Concurrent.ConcurrentQueue<CopilotTrace> _traces = new();

    public IReadOnlyList<CopilotTrace> Traces => [.. _traces];

    public Task WriteAsync(CopilotTrace trace, CancellationToken ct)
    {
        _traces.Enqueue(trace);
        return Task.CompletedTask;
    }
}
