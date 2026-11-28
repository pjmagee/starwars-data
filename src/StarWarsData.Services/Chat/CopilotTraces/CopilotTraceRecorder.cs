using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using StarWarsData.Models;
using StarWarsData.Models.Entities;
using StarWarsData.Services.AI;
using StarWarsData.Services.AI.RequestContext;

namespace StarWarsData.Services.Chat.CopilotTraces;

/// <summary>
/// Records one privacy-safe <see cref="CopilotTrace"/> per <c>POST /copilot/stream</c>
/// (spec 046 FR-7 — Copilot conversations were not persisted anywhere, so there was nothing to
/// analyse). Wired in <c>ApiService/Program.cs</c> after the envelope parser and the rate limiter.
/// <para>
/// It observes; it never alters the request, the response, or the agent pipeline:
/// request-side facts come from the buffered AG-UI body and the scoped
/// <see cref="CurrentRequestContext"/>; tool and token facts come from the OpenTelemetry spans the
/// chat pipeline already emits (<see cref="CopilotTraceCollector"/>). The row is written
/// fire-and-forget after the stream ends — a slow or failing sink cannot delay or fail a turn.
/// </para>
/// <para>What is and is not stored: see <see cref="CopilotTrace"/>.</para>
/// </summary>
public static class CopilotTraceMiddleware
{
    public static bool IsCopilotPost(HttpContext context) => context.Request.Method == "POST" && context.Request.Path.StartsWithSegments("/copilot/stream");

    public static async Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        var settings = context.RequestServices.GetService<IOptions<SettingsOptions>>()?.Value;
        var sink = context.RequestServices.GetService<ICopilotTraceSink>();
        if (!IsCopilotPost(context) || sink is null || settings is not { CopilotTracesEnabled: true })
        {
            await next(context);
            return;
        }

        var facts = CopilotTraceRequestFacts.Empty;
        try
        {
            context.Request.EnableBuffering();
            context.Request.Body.Position = 0;
            using var doc = await JsonDocument.ParseAsync(context.Request.Body, default, context.RequestAborted);
            facts = CopilotTraceRequestFacts.Parse(doc.RootElement);
        }
        catch (Exception ex) when (ex is JsonException or IOException or OperationCanceledException)
        {
            // Best effort: an unreadable body still gets a (sparser) trace.
        }
        finally
        {
            if (context.Request.Body.CanSeek)
                context.Request.Body.Position = 0;
        }

        var collector = new CopilotTraceCollector();
        var started = TimeProvider.System.GetUtcNow().UtcDateTime;
        var sw = Stopwatch.StartNew();
        var outcome = CopilotTraceOutcomes.Completed;
        using var activity = CopilotTraceCollector.Begin(collector);
        try
        {
            await next(context);
        }
        catch (OperationCanceledException)
        {
            outcome = CopilotTraceOutcomes.Cancelled;
            throw;
        }
        catch
        {
            outcome = CopilotTraceOutcomes.Error;
            throw;
        }
        finally
        {
            sw.Stop();
            if (outcome == CopilotTraceOutcomes.Completed && context.RequestAborted.IsCancellationRequested)
                outcome = CopilotTraceOutcomes.Cancelled;

            var request = context.RequestServices.GetService<CurrentRequestContext>();
            var trace = CopilotTraceBuilder.Build(
                facts,
                request,
                collector,
                authenticated: !string.IsNullOrEmpty(context.Request.Headers["X-User-Id"].FirstOrDefault()),
                byok: context.Items.TryGetValue("HasByok", out var b) && b is true,
                statusCode: context.Response.StatusCode,
                outcome,
                durationMs: sw.ElapsedMilliseconds,
                createdAt: started,
                retentionDays: settings.CopilotTraceRetentionDays
            );
            var logger = context.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("CopilotTrace");
            _ = WriteAsync(sink, trace, logger);
        }
    }

    static async Task WriteAsync(ICopilotTraceSink sink, CopilotTrace trace, ILogger? logger)
    {
        try
        {
            await sink.WriteAsync(trace, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "Failed to persist Copilot trace (page {Page}); the turn itself was unaffected.", trace.Page);
        }
    }
}

/// <summary>
/// The request-side facts a trace needs, read from the AG-UI <c>RunAgentInput</c> body. Counts,
/// lengths and tool <em>names</em> only — message text is measured, never copied.
/// </summary>
public sealed partial record CopilotTraceRequestFacts(
    string? ConversationKey,
    int TurnIndex,
    bool Continuation,
    int HistoryMessages,
    int PromptChars,
    int ClientToolsDeclared,
    IReadOnlyList<string> ClientToolCalls,
    string? SubjectKind,
    bool HasSelection
)
{
    public static readonly CopilotTraceRequestFacts Empty = new(null, 0, false, 0, 0, 0, [], null, false);

    public static CopilotTraceRequestFacts Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return Empty;

        var declared = new HashSet<string>(StringComparer.Ordinal);
        if (root.TryGetProperty("tools", out var tools) && tools.ValueKind == JsonValueKind.Array)
            foreach (var t in tools.EnumerateArray())
                if (t.ValueKind == JsonValueKind.Object && t.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String)
                    declared.Add(n.GetString()!);

        var messages = root.TryGetProperty("messages", out var m) && m.ValueKind == JsonValueKind.Array ? m.EnumerateArray().ToList() : [];
        var lastUser = -1;
        var userTurns = 0;
        for (var i = 0; i < messages.Count; i++)
        {
            if (Role(messages[i]) != "user")
                continue;
            userTurns++;
            lastUser = i;
        }

        var prompt = lastUser >= 0 && messages[lastUser].TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() ?? "" : "";
        var envelope = LeadingEnvelopeRegex().Match(prompt);

        // Everything after the last user message was produced during this turn: the browser sends
        // it back when it returns page-control tool results. Completed client calls = calls to a
        // declared frontend tool that have a matching tool-result message.
        var answered = new HashSet<string>(StringComparer.Ordinal);
        for (var i = lastUser + 1; i < messages.Count; i++)
            if (Role(messages[i]) == "tool" && messages[i].TryGetProperty("toolCallId", out var id) && id.ValueKind == JsonValueKind.String)
                answered.Add(id.GetString()!);

        var clientCalls = new List<string>();
        for (var i = lastUser + 1; i < messages.Count && lastUser >= 0; i++)
        {
            if (Role(messages[i]) != "assistant" || !messages[i].TryGetProperty("toolCalls", out var calls) || calls.ValueKind != JsonValueKind.Array)
                continue;
            foreach (var call in calls.EnumerateArray())
            {
                if (call.ValueKind != JsonValueKind.Object || !call.TryGetProperty("function", out var fn) || fn.ValueKind != JsonValueKind.Object)
                    continue;
                var name = fn.TryGetProperty("name", out var fnName) && fnName.ValueKind == JsonValueKind.String ? fnName.GetString() : null;
                var callId = call.TryGetProperty("id", out var cid) && cid.ValueKind == JsonValueKind.String ? cid.GetString() : null;
                if (name is not null && callId is not null && declared.Contains(name) && answered.Contains(callId))
                    clientCalls.Add(name);
            }
        }

        return new CopilotTraceRequestFacts(
            ConversationKey: root.TryGetProperty("threadId", out var thread) && thread.ValueKind == JsonValueKind.String && thread.GetString() is { Length: > 0 } tid ? HashKey(tid) : null,
            TurnIndex: userTurns,
            Continuation: lastUser >= 0 && lastUser < messages.Count - 1,
            HistoryMessages: messages.Count,
            PromptChars: Math.Max(0, prompt.Length - envelope.Length),
            ClientToolsDeclared: declared.Count,
            ClientToolCalls: clientCalls,
            SubjectKind: SubjectKindRegex().Match(envelope.Value) is { Success: true } sk ? sk.Groups[1].Value.Trim() : null,
            HasSelection: envelope.Value.Contains("[SELECTION:", StringComparison.OrdinalIgnoreCase)
        );
    }

    static string? Role(JsonElement message) => message.ValueKind == JsonValueKind.Object && message.TryGetProperty("role", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;

    /// <summary>One-way, truncated hash: enough to group a conversation's turns, useless for looking anything up elsewhere.</summary>
    public static string HashKey(string threadId) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(threadId)))[..16];

    // Same shape as the Frontend's ChatEnvelope.Strip: one or more leading [KEY: value] tags.
    [GeneratedRegex(@"^\s*(?:\[(?:CONTINUITY|PREFER|PAGE|SUBJECT|FACETS|SELECTION|EFFORT|REALM):(?:\\.|[^\]\\])*\]\s*)+", RegexOptions.IgnoreCase)]
    private static partial Regex LeadingEnvelopeRegex();

    // [SUBJECT: Kind #123 "Name"] → Kind
    [GeneratedRegex(@"\[SUBJECT:\s*([A-Za-z][A-Za-z0-9_ ]{0,40}?)\s*(?:#\d+\s*)?""", RegexOptions.IgnoreCase)]
    private static partial Regex SubjectKindRegex();
}

/// <summary>Pure assembly of the stored row — unit-tested without HTTP or MongoDB.</summary>
public static class CopilotTraceBuilder
{
    public static CopilotTrace Build(
        CopilotTraceRequestFacts facts,
        ICurrentRequestContext? request,
        CopilotTraceCollector collector,
        bool authenticated,
        bool byok,
        int statusCode,
        string outcome,
        long durationMs,
        DateTime createdAt,
        int retentionDays
    )
    {
        var (tools, models) = collector.Snapshot();
        var agent = models.Where(c => c.Agent).ToList();
        var aux = models.Where(c => !c.Agent).ToList();
        return new CopilotTrace
        {
            CreatedAt = createdAt,
            ExpiresAt = createdAt.AddDays(Math.Max(1, retentionDays)),
            ConversationKey = facts.ConversationKey,
            TurnIndex = facts.TurnIndex,
            Continuation = facts.Continuation,
            Authenticated = authenticated,
            Byok = byok,
            Page = request?.Page,
            SubjectKind = facts.SubjectKind,
            SubjectId = request?.SubjectId,
            Continuity = request?.Continuity?.ToString() ?? "Both",
            HasSelection = facts.HasSelection,
            RequestedEffort = request?.ReasoningEffort,
            PromptChars = facts.PromptChars,
            HistoryMessages = facts.HistoryMessages,
            ClientToolsDeclared = facts.ClientToolsDeclared,
            ClientToolCalls = [.. facts.ClientToolCalls],
            ServerToolCalls = [.. tools.Select(t => new CopilotTraceToolCall(t.Name, t.Ms, t.Outcome))],
            EmptyResults = tools.Count(t => t.Outcome == CopilotTraceOutcomes.ToolEmpty),
            ToolErrors = tools.Count(t => t.Outcome == CopilotTraceOutcomes.ToolError),
            ModelCalls = agent.Count,
            AuxModelCalls = aux.Count,
            Model = agent.Select(c => c.Model).FirstOrDefault(n => n.Length > 0),
            InputTokens = agent.Sum(c => c.InputTokens),
            CachedInputTokens = agent.Sum(c => c.CachedInputTokens),
            OutputTokens = agent.Sum(c => c.OutputTokens),
            ReasoningTokens = agent.Sum(c => c.ReasoningTokens),
            Blocked = agent.Count == 0 && aux.Count > 0 && tools.Count == 0 && outcome == CopilotTraceOutcomes.Completed,
            DurationMs = durationMs,
            StatusCode = statusCode,
            Outcome = outcome,
        };
    }
}

/// <summary>
/// Per-request accumulator fed by an <see cref="ActivityListener"/> over the GenAI spans the chat
/// pipeline emits (<c>.UseOpenTelemetry()</c> on the agent and classifier clients, plus
/// <c>FunctionInvokingChatClient</c>'s <c>execute_tool</c> spans). The middleware opens a
/// <c>copilot.turn</c> activity carrying the collector; every span stopped beneath it is reduced
/// to a name, a duration, an outcome and token counts. Span content (prompts, arguments, results)
/// is read only to classify a result as empty/error and is never retained.
/// </summary>
public sealed class CopilotTraceCollector
{
    public sealed record ToolSpan(DateTime StartedUtc, string Name, long Ms, string Outcome);

    public sealed record ModelSpan(DateTime StartedUtc, string Model, bool Agent, long InputTokens, long CachedInputTokens, long OutputTokens, long ReasoningTokens);

    public static readonly ActivitySource Source = new("StarWarsData.CopilotTrace");
    const string TurnActivityName = "copilot.turn";
    const string CollectorProperty = "starwars.copilot_trace.collector";

    static readonly Lock ListenerGate = new();
    static ActivityListener? _listener;

    readonly Lock _gate = new();
    readonly List<ToolSpan> _tools = [];
    readonly List<ModelSpan> _models = [];

    /// <summary>Starts the scope activity for one request; dispose it when the response has been written.</summary>
    public static Activity? Begin(CopilotTraceCollector collector)
    {
        EnsureListening();
        var activity = Source.StartActivity(TurnActivityName);
        activity?.SetCustomProperty(CollectorProperty, collector);
        return activity;
    }

    public (IReadOnlyList<ToolSpan> Tools, IReadOnlyList<ModelSpan> Models) Snapshot()
    {
        lock (_gate)
            return ([.. _tools.OrderBy(t => t.StartedUtc)], [.. _models.OrderBy(m => m.StartedUtc)]);
    }

    public void AddTool(ToolSpan span)
    {
        lock (_gate)
            _tools.Add(span);
    }

    public void AddModel(ModelSpan span)
    {
        lock (_gate)
            _models.Add(span);
    }

    static void EnsureListening()
    {
        if (_listener is not null)
            return;
        lock (ListenerGate)
        {
            if (_listener is not null)
                return;
            var listener = new ActivityListener
            {
                ShouldListenTo = s => s.Name == Source.Name || s.Name.Contains("Extensions.AI", StringComparison.Ordinal),
                // AllData (not AllDataAndRecorded): we need the tags populated, but must not force
                // spans the OpenTelemetry sampler dropped into the export pipeline.
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                ActivityStopped = OnStopped,
            };
            ActivitySource.AddActivityListener(listener);
            _listener = listener;
        }
    }

    static void OnStopped(Activity activity)
    {
        if (activity.Source.Name == Source.Name)
            return;

        CopilotTraceCollector? collector = null;
        var underToolLoop = false;
        for (var a = activity.Parent; a is not null; a = a.Parent)
        {
            if (a.GetTagItem("gen_ai.operation.name") as string == "orchestrate_tools" || a.OperationName.StartsWith("orchestrate_tools", StringComparison.Ordinal))
                underToolLoop = true;
            if (a.OperationName == TurnActivityName && a.GetCustomProperty(CollectorProperty) is CopilotTraceCollector c)
            {
                collector = c;
                break;
            }
        }
        if (collector is null)
            return;

        switch (activity.GetTagItem("gen_ai.operation.name") as string)
        {
            case "execute_tool":
                var failed = activity.Status == ActivityStatusCode.Error || activity.GetTagItem("error.type") is not null;
                var result = activity.GetTagItem("gen_ai.tool.call.result") as string;
                var outcome =
                    failed || ToolResultHeuristics.IsError(result) ? CopilotTraceOutcomes.ToolError
                    : result is not null && ToolResultHeuristics.IsEmpty(result) ? CopilotTraceOutcomes.ToolEmpty
                    : CopilotTraceOutcomes.ToolOk;
                collector.AddTool(new ToolSpan(activity.StartTimeUtc, activity.GetTagItem("gen_ai.tool.name") as string ?? activity.DisplayName, (long)activity.Duration.TotalMilliseconds, outcome));
                break;

            case "chat":
                var input = AsLong(activity.GetTagItem("gen_ai.usage.input_tokens"));
                var output = AsLong(activity.GetTagItem("gen_ai.usage.output_tokens"));
                if (input is null && output is null)
                    break;
                collector.AddModel(
                    new ModelSpan(
                        activity.StartTimeUtc,
                        activity.GetTagItem("gen_ai.response.model") as string ?? activity.GetTagItem("gen_ai.request.model") as string ?? "",
                        underToolLoop,
                        input ?? 0,
                        AsLong(activity.GetTagItem("gen_ai.usage.cache_read.input_tokens")) ?? 0,
                        output ?? 0,
                        AsLong(activity.GetTagItem("gen_ai.usage.reasoning.output_tokens")) ?? 0
                    )
                );
                break;
        }
    }

    static long? AsLong(object? v) =>
        v switch
        {
            long l => l,
            int i => i,
            string s when long.TryParse(s, out var p) => p,
            _ => null,
        };
}

/// <summary>Where finished traces go. Production: <see cref="MongoCopilotTraceSink"/>.</summary>
public interface ICopilotTraceSink
{
    Task WriteAsync(CopilotTrace trace, CancellationToken ct);
}
