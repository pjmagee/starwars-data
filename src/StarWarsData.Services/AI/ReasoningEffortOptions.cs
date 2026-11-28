using Microsoft.Extensions.AI;

namespace StarWarsData.Services.AI;

/// <summary>
/// Single place that maps the string reasoning-effort settings (<c>Settings.*ReasoningEffort</c>,
/// the <c>[EFFORT: x]</c> envelope tag) onto M.E.AI's first-class
/// <see cref="ChatOptions.Reasoning"/> / <see cref="ReasoningOptions.Effort"/>. The OpenAI
/// Responses adapter (<c>Microsoft.Extensions.AI.OpenAI</c>, <c>AsIChatClient</c> over
/// <c>ResponsesClient</c>) translates that to <c>reasoning.effort</c> on the wire.
///
/// Policy (ADR-012, amended 2026-11-28): an explicit level — including <c>"none"</c> — is always
/// sent as <c>reasoning.effort</c>. Empty/null means <b>model default</b>: nothing is sent and the
/// request is byte-identical to an unwrapped client (the default is <c>none</c> for the gpt-5.4
/// family but <c>medium</c> for gpt-6-luna / gpt-6.1-terra / gpt-5.6). Unknown values are ignored
/// (also "not sent"). Note that some models reject <c>none</c> (gpt-6.2-sol).
/// </summary>
public static class ReasoningEffortOptions
{
    /// <summary>Canonical lower-case level names, ordered by rank.</summary>
    static readonly string[] Levels = ["none", "low", "medium", "high", "xhigh"];

    /// <summary>
    /// Normalises a setting / tag value to a canonical level (<c>none|low|medium|high|xhigh</c>),
    /// or null when empty or unrecognised. Accepts <c>extrahigh</c> / <c>extra_high</c> as
    /// aliases for <c>xhigh</c>.
    /// </summary>
    public static string? Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var v = value.Trim().ToLowerInvariant();
        if (v is "extrahigh" or "extra_high" or "extra-high")
            v = "xhigh";
        return Array.IndexOf(Levels, v) >= 0 ? v : null;
    }

    /// <summary>Rank of a level (none=0 … xhigh=4); -1 when empty/unrecognised.</summary>
    public static int Rank(string? value) => Normalize(value) is { } v ? Array.IndexOf(Levels, v) : -1;

    /// <summary>
    /// Maps a level to the M.E.AI enum. Returns null for empty/unknown, meaning
    /// "leave <see cref="ChatOptions.Reasoning"/> unset" (model default).
    /// </summary>
    public static ReasoningEffort? ToReasoningEffort(string? value) =>
        Normalize(value) switch
        {
            "none" => ReasoningEffort.None,
            "low" => ReasoningEffort.Low,
            "medium" => ReasoningEffort.Medium,
            "high" => ReasoningEffort.High,
            "xhigh" => ReasoningEffort.ExtraHigh,
            _ => null,
        };

    /// <summary>
    /// Returns <paramref name="options"/> with <see cref="ChatOptions.Reasoning"/> set to
    /// <paramref name="effort"/>. When the effort is empty/unknown the SAME instance is
    /// returned untouched (possibly null) so the model default applies. Otherwise the
    /// options are cloned (never mutates a shared agent-level <see cref="ChatOptions"/>) and any
    /// existing <see cref="ReasoningOptions.Output"/> is preserved. Above <c>none</c>,
    /// <see cref="ChatOptions.Temperature"/> / <see cref="ChatOptions.TopP"/> are cleared because
    /// reasoning models reject them.
    /// </summary>
    public static ChatOptions? Apply(ChatOptions? options, string? effort)
    {
        if (ToReasoningEffort(effort) is not { } level)
            return options;

        var clone = options?.Clone() ?? new ChatOptions();
        clone.Reasoning = new ReasoningOptions { Effort = level, Output = clone.Reasoning?.Output };
        if (level != ReasoningEffort.None)
        {
            // Reasoning models reject sampling parameters once reasoning is on (gpt-6-luna:
            // "Unsupported parameter: 'temperature' is not supported with this model"). The topic
            // guardrail sets Temperature = 0 and fails OPEN on errors, so without this a raised
            // classifier effort would silently disable the guardrail (eval, 2026-11-28).
            clone.Temperature = null;
            clone.TopP = null;
        }
        return clone;
    }

    /// <summary>
    /// Returns <paramref name="options"/> with <see cref="ReasoningOptions.Output"/> set to
    /// <see cref="ReasoningOutput.Summary"/> (OpenAI Responses <c>reasoning.summary</c>), keeping any
    /// effort already applied. Clones; never mutates a shared <see cref="ChatOptions"/>. Used only for
    /// elevated ("Think harder") requests so the UI can show the model's reasoning summary — never
    /// raw chain of thought (issue #42).
    /// </summary>
    public static ChatOptions WithReasoningSummary(ChatOptions? options)
    {
        var clone = options?.Clone() ?? new ChatOptions();
        clone.Reasoning = new ReasoningOptions { Effort = clone.Reasoning?.Effort, Output = ReasoningOutput.Summary };
        return clone;
    }

    /// <summary>
    /// Resolves the effective effort for one request.
    /// <list type="bullet">
    /// <item>Starts at <paramref name="surfaceDefault"/>.</item>
    /// <item>When <paramref name="elevationAllowed"/> and <paramref name="requested"/> is a valid
    /// level, the requested level is clamped to <paramref name="max"/> and used only if it is
    /// HIGHER than the default (a request can raise effort, never lower it).</item>
    /// <item>Anonymous (not allowed) requests and garbage values always get the default.</item>
    /// </list>
    /// Returns the canonical level (<c>"none"</c> included — it is sent), or null when nothing
    /// should be sent (model default).
    /// </summary>
    public static string? Resolve(string? surfaceDefault, string? requested, bool elevationAllowed, string? max)
    {
        var effective = Normalize(surfaceDefault);
        if (elevationAllowed && Normalize(requested) is { } req && Rank(max) > 0)
        {
            var reqRank = Math.Min(Rank(req), Rank(max));
            if (reqRank > Math.Max(Rank(effective), 0))
                effective = Levels[reqRank];
        }

        return effective;
    }

    /// <summary>True when <see cref="Resolve"/> would raise the effort above the surface default.</summary>
    public static bool IsElevated(string? surfaceDefault, string? requested, bool elevationAllowed, string? max) =>
        Math.Max(Rank(Resolve(surfaceDefault, requested, elevationAllowed, max)), 0) > Math.Max(Rank(surfaceDefault), 0);
}
