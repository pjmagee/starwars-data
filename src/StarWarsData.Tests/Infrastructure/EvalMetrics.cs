using System.Text.Json;
using Microsoft.Extensions.AI;

namespace StarWarsData.Tests.Infrastructure;

/// <summary>
/// Eval-run knobs and metrics for the Agent tier (issue #42 §C). Every knob is an env var so one
/// test binary can be run against several model / effort / tier combinations:
/// <list type="bullet">
/// <item><c>EVAL_MODEL</c> — model under test (default <c>Settings.OpenAiModel</c>).</item>
/// <item><c>EVAL_REASONING_EFFORT</c> — effort under test (default <c>Settings.AskReasoningEffort</c>; <c>default</c> = model default, not sent).</item>
/// <item><c>EVAL_SERVICE_TIER</c> — tier for every eval call (default <c>default</c>, so evals never bill at Priority).</item>
/// <item><c>EVAL_EVALUATOR_MODEL</c> — LLM-judge model, held constant across runs (default <c>gpt-5.4-mini</c>).</item>
/// <item><c>EVAL_METRICS_FILE</c> — when set, one JSON line per model run / evaluation is appended (tokens, latency, score).</item>
/// </list>
/// </summary>
public static class EvalMetrics
{
    static readonly object FileLock = new();

    public static string Model => Env("EVAL_MODEL") ?? new StarWarsData.Models.SettingsOptions().OpenAiModel;

    /// <summary>
    /// Effort under test. Unset → production's <c>Settings.AskReasoningEffort</c>; the literal
    /// <c>default</c> → empty (model default, nothing sent).
    /// </summary>
    public static string? ReasoningEffort => EffortFor(new StarWarsData.Models.SettingsOptions().AskReasoningEffort);

    /// <summary>Effort under test for a surface: <c>EVAL_REASONING_EFFORT</c> when set, else <paramref name="surfaceDefault"/>.</summary>
    public static string? EffortFor(string? surfaceDefault) =>
        Env("EVAL_REASONING_EFFORT") switch
        {
            null => surfaceDefault,
            "default" => "",
            var v => v,
        };

    public static string ServiceTier => Env("EVAL_SERVICE_TIER") ?? "default";
    public static string EvaluatorModel => Env("EVAL_EVALUATOR_MODEL") ?? "gpt-5.4-mini";

    static string? Env(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v.Trim() : null;

    /// <summary>Appends one JSON line to <c>EVAL_METRICS_FILE</c> (no-op when unset) and echoes it to stdout.</summary>
    public static void Record(object record)
    {
        var line = JsonSerializer.Serialize(record);
        Console.WriteLine($"[EVAL] {line}");
        if (Env("EVAL_METRICS_FILE") is not { } path)
            return;
        lock (FileLock)
            File.AppendAllText(path, line + Environment.NewLine);
    }

    /// <summary>Accumulates <see cref="UsageDetails"/> over every model call that passes through <see cref="Middleware"/>.</summary>
    public sealed class UsageAccumulator
    {
        public long Input;
        public long CachedInput;
        public long Output;
        public long Reasoning;
        public int Calls;
        public int Errors;
        public string? LastError;

        public void Add(UsageDetails? u)
        {
            Interlocked.Increment(ref Calls);
            if (u is null)
                return;
            Interlocked.Add(ref Input, u.InputTokenCount ?? 0);
            Interlocked.Add(ref CachedInput, u.CachedInputTokenCount ?? 0);
            Interlocked.Add(ref Output, u.OutputTokenCount ?? 0);
            Interlocked.Add(ref Reasoning, u.ReasoningTokenCount ?? 0);
        }

        public Func<IChatClient, IChatClient> Middleware => inner => new UsageClient(inner, this);

        public object ToRecord() =>
            new
            {
                input = Input,
                cachedInput = CachedInput,
                output = Output,
                reasoning = Reasoning,
                calls = Calls,
                errors = Errors,
                lastError = LastError,
            };
    }

    sealed class UsageClient(IChatClient inner, UsageAccumulator acc) : DelegatingChatClient(inner)
    {
        public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            try
            {
                var r = await base.GetResponseAsync(messages, options, cancellationToken);
                acc.Add(r.Usage);
                return r;
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref acc.Errors);
                acc.LastError = ex.Message;
                throw;
            }
        }
    }
}
