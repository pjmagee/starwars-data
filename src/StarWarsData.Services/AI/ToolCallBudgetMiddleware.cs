using System.Runtime.CompilerServices;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using StarWarsData.Services.AI.Guardrails;

namespace StarWarsData.Services;

/// <summary>
/// Function-calling middleware that caps the number of tool invocations per agent run
/// and emits diagnostics so we can see when (and which tools) blow the budget.
///
/// The framework already enforces <see cref="FunctionInvokingChatClient.MaximumIterationsPerRequest"/>
/// at the iteration (round-trip) level. This middleware adds a finer-grained cap at the
/// individual tool-call level, plus structured logging of every call so OTel-backed
/// dashboards can spot fan-out regressions. Past the hard limit data calls are refused but
/// the turn is still allowed to answer (one more model iteration; render tools keep working) —
/// a budget stop must never leave the user with an empty reply.
///
/// Also exposes an agent-run wrapper (<see cref="RunStreamingAsync"/> / <see cref="RunAsync"/>)
/// that resets the per-run counter at the start of each agent invocation and logs an
/// end-of-turn summary at Information level: "Run summary — N tool calls: name1, name2, ...".
/// This gives observability into the tool-call sequence without requiring Debug-level logging
/// of every individual call.
///
/// The counters live on the shared <see cref="AgentTurnState"/> (ADR-014), which is thread-safe
/// (tools run concurrently) and stays pinned across streaming yields. Before spec 046 the
/// counter was a plain <c>AsyncLocal</c> assigned once inside the streaming iterator: it was
/// rolled back after the first yielded update, so on streaming runs — the only kind production
/// serves — neither the hard limit nor the duplicate-render guard ever fired.
/// </summary>
public sealed class ToolCallBudgetMiddleware
{
    readonly int _softWarnAt;
    readonly int _hardLimit;
    readonly int? _lastDataIteration;
    readonly ILogger _logger;

    /// <param name="iterationLimit">
    /// The tool loop's <see cref="FunctionInvokingChatClient.MaximumIterationsPerRequest"/>, when it
    /// should be honoured gracefully. A model that makes one call per step reaches that cap before
    /// the call budget, and the loop then simply stops: tool results and no answer on the page.
    /// With the limit known, data calls are refused from the step before the last, so the last
    /// step is spent answering (the same "refuse, then one more iteration" rule as the hard limit).
    /// </param>
    public ToolCallBudgetMiddleware(int softWarnAt, int hardLimit, ILogger logger, int? iterationLimit = null)
    {
        if (iterationLimit is < 3)
            throw new ArgumentOutOfRangeException(nameof(iterationLimit));
        // Iterations are 0-based: with a limit of N the last step that can still act is N-1, so
        // the last step that may fetch data is N-3 and step N-2 is where the refusal lands.
        _lastDataIteration = iterationLimit - 3;
        if (hardLimit < 1)
            throw new ArgumentOutOfRangeException(nameof(hardLimit));
        if (softWarnAt < 1 || softWarnAt > hardLimit)
            throw new ArgumentOutOfRangeException(nameof(softWarnAt));
        _softWarnAt = softWarnAt;
        _hardLimit = hardLimit;
        _logger = logger;
    }

    /// <summary>
    /// Agent-run middleware (non-streaming): joins (or opens) the turn, runs the inner
    /// agent, then logs a summary of the tool-call sequence and total count.
    /// </summary>
    public async Task<AgentResponse> RunAsync(IEnumerable<ChatMessage> messages, AgentSession? session, AgentRunOptions? options, AIAgent innerAgent, CancellationToken cancellationToken)
    {
        var turn = AgentTurnState.GetOrCreate(out _);
        turn.ToolCallHardLimit = _hardLimit;
        try
        {
            return await innerAgent.RunAsync(messages, session, options, cancellationToken);
        }
        finally
        {
            LogRunSummary(turn);
        }
    }

    /// <summary>
    /// Agent-run middleware (streaming): same as <see cref="RunAsync"/> but for streaming runs.
    /// The turn is re-pinned on every pull (<see cref="AgentTurnState.PinAsync{T}"/>) so the
    /// counters survive the yields. Logs the summary after the response stream completes.
    /// </summary>
    public async IAsyncEnumerable<AgentResponseUpdate> RunStreamingAsync(
        IEnumerable<ChatMessage> messages,
        AgentSession? session,
        AgentRunOptions? options,
        AIAgent innerAgent,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        var turn = AgentTurnState.Current ?? new AgentTurnState();
        turn.ToolCallHardLimit = _hardLimit;
        try
        {
            await foreach (var update in AgentTurnState.PinAsync(turn, innerAgent.RunStreamingAsync(messages, session, options, cancellationToken), cancellationToken))
            {
                yield return update;
            }
        }
        finally
        {
            LogRunSummary(turn);
        }
    }

    void LogRunSummary(AgentTurnState turn)
    {
        var (count, calls, renders) = turn.BudgetSnapshot();
        if (count == 0 || !turn.TryClaimSummary())
            return;

        // Guard the string.Join cost — Info-level logs are typically enabled but be defensive.
        if (!_logger.IsEnabled(LogLevel.Information))
            return;

        _logger.LogInformation(
            "ToolCallBudget: run summary — {Count} tool call(s): [{Calls}]. Render tools: [{Renders}]. Skills loaded: [{Skills}]",
            count,
            calls,
            renders,
            string.Join(", ", turn.SkillCalls)
        );
    }

    public async ValueTask<object?> InvokeAsync(
        AIAgent agent,
        FunctionInvocationContext context,
        Func<FunctionInvocationContext, CancellationToken, ValueTask<object?>> next,
        CancellationToken cancellationToken
    )
    {
        // Outside an agent run (a tool invoked directly) there is no turn; count against a throwaway one.
        var turn = AgentTurnState.Current ?? new AgentTurnState();
        var name = context.Function.Name;

        // Loading a playbook (Agent Skills) is not a data call: it is not counted, never refused
        // by the hard limit and never blocks a render. Repeats are served from the guardrail's
        // cache, and the tool loop's own iteration cap still bounds a model that only loads skills.
        if (AgentGuardrailOptions.IsSkillTool(name))
        {
            turn.RegisterSkillCall(name);
            _logger.LogDebug("Skill call (not budgeted): {ToolName}", name);
            return await next(context, cancellationToken);
        }

        var count = turn.RegisterToolCall(name);

        // Duplicate render guard: every visualization render tool is expected to be called at most
        // once per agent run. A second call with the same render_* name means the model is looping
        // on "did it render?" — we terminate and return a sentinel so it stops and writes the
        // final answer. Different render tools (e.g. render_markdown + render_data_table) are
        // still allowed together because each is keyed separately in the HashSet.
        if (name.StartsWith("render_", StringComparison.Ordinal))
        {
            if (!turn.TryMarkRender(name))
            {
                _logger.LogWarning("ToolCallBudget: duplicate render tool {ToolName} blocked at call #{Count}. Calls so far: {Calls}", name, count, turn.BudgetSnapshot().Calls);
                GuardrailTelemetry.Record(null, GuardrailTelemetry.Names.ToolBudget, "duplicate_render", name, turn: turn);
                context.Terminate = true;
                // Wrap the short-circuit value in a POCO so the AGUI hosting layer takes its
                // structured JSON serialization path (SerializeResultContent line 7230). A raw
                // string is written to the wire unquoted and AGUIChatClient.DeserializeResultIfAvailable
                // chokes parsing it back as JsonElement — see Design-041 root-cause notes.
                return new BlockedResult(
                    $"Duplicate render call blocked: '{name}' was already invoked this turn. The first call's output is already on screen. End the turn now — do not call any render tool again."
                );
            }
        }

        // Hard limit: no more DATA calls run this turn. The loop is not terminated on the spot —
        // FunctionInvokingChatClient makes no further model call after Terminate, so the turn
        // would end with tool results and no answer at all (a blank reply on the page). Instead
        // the over-limit calls of this iteration are refused and the model gets exactly one more
        // iteration to answer from what it has. Render tools stay available past the limit: they
        // are the Ask page's answer channel and read no data (the duplicate-render guard above
        // still bounds them). A data call in a LATER iteration means the model ignored the
        // refusal, and only then is the loop terminated.
        // Iteration cap: the same graceful stop, triggered by steps instead of calls.
        if (_lastDataIteration is { } lastDataIteration && context.Iteration > lastDataIteration && !name.StartsWith("render_", StringComparison.Ordinal))
        {
            _logger.LogWarning(
                "ToolCallBudget: step {Iteration} is past the last data step {Last}; refusing {ToolName} so the turn can answer. Calls so far: {Calls}",
                context.Iteration,
                lastDataIteration,
                name,
                turn.BudgetSnapshot().Calls
            );
            GuardrailTelemetry.Record(null, GuardrailTelemetry.Names.ToolBudget, "iteration_limit", name, turn: turn);
            return new BlockedResult("This turn is out of steps. No further data tool calls will run. Answer now with what you already have.");
        }

        if (count > _hardLimit && !name.StartsWith("render_", StringComparison.Ordinal))
        {
            var ignoredRefusal = context.Iteration > turn.MarkBudgetStop(context.Iteration);
            _logger.LogWarning(
                "ToolCallBudget: hard limit {Limit} exceeded by call to {ToolName}. {Action}. Calls so far: {Calls}",
                _hardLimit,
                name,
                ignoredRefusal ? "Refusal ignored — terminating function loop" : "Refusing data calls; one more iteration to answer",
                turn.BudgetSnapshot().Calls
            );
            GuardrailTelemetry.Record(null, GuardrailTelemetry.Names.ToolBudget, ignoredRefusal ? "hard_limit_terminated" : "hard_limit", name, turn: turn);
            if (ignoredRefusal)
                context.Terminate = true;
            return new BlockedResult($"Tool call budget exceeded ({_hardLimit}). No further data tool calls will run this turn. Answer now with what you already have.");
        }

        if (count == _softWarnAt)
        {
            _logger.LogWarning("ToolCallBudget: soft threshold {Threshold} reached at {ToolName}. Calls so far: {Calls}", _softWarnAt, name, turn.BudgetSnapshot().Calls);
            GuardrailTelemetry.Record(null, GuardrailTelemetry.Names.ToolBudget, "soft_threshold", name, turn: turn);
        }

        _logger.LogDebug("ToolCall #{Count}: {ToolName}", count, name);

        object? result;
        try
        {
            result = await next(context, cancellationToken);
        }
        catch (Exception ex)
        {
            // When a tool's invocation throws (arg-binding failure, unhandled exception,
            // cancellation), M.E.AI substitutes an 'Error: Function failed. Exception: ...'
            // string in the result that AGUI hosting then writes raw to the wire — see
            // Design-041 root-cause notes. Logging here gives us the actual exception +
            // bad arguments without instrumenting the SSE stream itself, which is the only
            // reliable way to chase model-arg-shape regressions.
            string argsJson;
            try
            {
                argsJson = System.Text.Json.JsonSerializer.Serialize(context.Arguments);
            }
            catch
            {
                argsJson = "<unserializable>";
            }
            if (argsJson.Length > 1200)
                argsJson = argsJson[..1200] + "...";
            _logger.LogError(ex, "ToolCall #{Count} {ToolName} threw: {Message}; args={Args}", count, name, ex.Message, argsJson);

            // SAFETY NET (Design-041): a render_* tool that throws — almost always an
            // argument-binding mismatch on a shape the model invented (years-as-numbers,
            // BCE ISO dates, numeric/bool table cells, nested objects where a scalar was
            // expected) — must NOT propagate. If it does, M.E.AI substitutes an unquoted
            // 'Error: Function failed…' string that AGUI hosting writes raw to the wire,
            // and AGUIChatClient's strict JsonElement parse chokes on it, killing the whole
            // turn with the "malformed response" banner. Instead we swallow the throw for
            // render_* tools and return a structured JSON error (via BlockedResult, which
            // takes AGUI hosting's JSON serialization path). The model sees a parseable
            // failed-render result and can retry with a corrected shape; the turn survives.
            // Non-render tools keep the original rethrow — their failures are real bugs we
            // want surfaced, not model-arg-shape noise.
            var inner = ex is System.Reflection.TargetInvocationException { InnerException: { } tie } ? tie : ex;

            // A render tool that says exactly what is wrong with its arguments (missing category
            // names, a graph with no labels) gets ONE corrected call this turn: the first call is
            // released from the duplicate-render guard and the loop continues. Ending the turn
            // here would leave the page with no answer for a mistake the model can fix.
            if (inner is RenderArgumentException && turn.TryUseRenderCorrection(name))
            {
                turn.ReleaseRender(name);
                GuardrailTelemetry.Record(null, GuardrailTelemetry.Names.ToolBudget, "render_rejected", name, turn: turn);
                return new BlockedResult(inner.Message);
            }

            if (name.StartsWith("render_", StringComparison.Ordinal))
            {
                GuardrailTelemetry.Record(null, GuardrailTelemetry.Names.ToolBudget, "render_failed", name, turn: turn);
                context.Terminate = true;
                return new BlockedResult(
                    $"The {name} tool could not render the arguments provided ({inner.Message}). "
                        + "This is usually a value-shape mismatch — e.g. years sent as numbers or dates "
                        + "instead of plain string labels, or numeric/boolean cells in a string table. "
                        + "Do NOT retry the same render call. Either retry once with corrected argument shapes "
                        + "(string labels, numeric data arrays, ISO dates only for real-world publication dates) "
                        + "or summarise the result in render_markdown instead."
                );
            }
            throw;
        }

        return result;
    }

    // POCO wrapper so middleware short-circuit results serialize as JSON on the AGUI wire.
    // See Design-041 root-cause notes: a raw-string FunctionResultContent.Result is written
    // unquoted by AGUI hosting and breaks AGUIChatClient's JsonElement parser.
    // `Blocked` is always true: the Ask page checks it so a short-circuited render_* result is
    // shown in the tool breadcrumb but never turned into an (empty) visualization.
    sealed record BlockedResult(
        [property: System.Text.Json.Serialization.JsonPropertyName("message")] string Message,
        [property: System.Text.Json.Serialization.JsonPropertyName("blocked")] bool Blocked = true
    );
}

public static class ToolCallBudgetExtensions
{
    /// <summary>
    /// Caps tool invocations per agent run, blocks duplicate render_* calls, and logs an
    /// Information-level run summary at the end of every turn so the tool-call sequence is
    /// visible in OTel structured logs without enabling Debug-level logging.
    /// <paramref name="hardLimit"/> terminates the function loop; <paramref name="softWarnAt"/>
    /// emits a warning log without stopping.
    /// </summary>
    public static AIAgentBuilder UseToolCallBudget(this AIAgentBuilder builder, int softWarnAt, int hardLimit, ILogger logger, int? iterationLimit = null)
    {
        var middleware = new ToolCallBudgetMiddleware(softWarnAt, hardLimit, logger, iterationLimit);
        // Two layers stacked: agent-run middleware (resets counter, logs end-of-turn summary)
        // wraps the function-call middleware (per-call enforcement of budget + duplicate guard).
        return builder.Use(runFunc: middleware.RunAsync, runStreamingFunc: middleware.RunStreamingAsync).Use(middleware.InvokeAsync);
    }
}
