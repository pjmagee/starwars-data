using System.Globalization;
using System.Text;
using System.Text.Json;

namespace StarWarsData.Tests.Infrastructure.Evals;

/// <summary>Machine-readable result of one eval run (<c>results.json</c>). Schema is additive — bump <see cref="SchemaVersion"/> on breaking changes.</summary>
public sealed record EvalRunReport
{
    public string SchemaVersion { get; init; } = "1";
    public string RunId { get; init; } = "";
    public string Label { get; init; } = "";
    public DateTime StartedUtc { get; init; }
    public double DurationSeconds { get; init; }
    public string? GitSha { get; init; }
    public string? GitBranch { get; init; }
    public bool GitDirty { get; init; }
    public string SuiteVersion { get; init; } = "";

    /// <summary>How many times each case was run (replicates expose run-to-run noise).</summary>
    public int Repeat { get; init; } = 1;
    public string Model { get; init; } = "";
    public string AskReasoningEffort { get; init; } = "";
    public string CopilotReasoningEffort { get; init; } = "";
    public string ServiceTier { get; init; } = "";
    public string ClassifierModel { get; init; } = "";
    public string JudgeModel { get; init; } = "";
    public bool McpEnabled { get; init; }
    public List<string> ParityNotes { get; init; } = [];
    public EvalSummary Summary { get; init; } = new();
    public Dictionary<string, EvalSummary> BySurface { get; init; } = [];
    public Dictionary<string, EvalSummary> ByCategory { get; init; } = [];

    /// <summary>One summary per replicate (present when <see cref="Repeat"/> &gt; 1) — the noise band used by comparisons.</summary>
    public List<EvalSummary> Replicates { get; init; } = [];

    /// <summary>
    /// Measured run-to-run noise per headline metric (<see cref="EvalMetric.Key"/> → absolute
    /// difference between this run and another run of the <em>same code</em>). Recorded on a
    /// baseline (<c>EVAL_NOISE_REFERENCE</c>) so comparisons do not report an A/A-sized wobble
    /// as an improvement or a regression.
    /// </summary>
    public Dictionary<string, double> NoiseFloor { get; init; } = [];
    public EvalSpend Spend { get; init; } = new();
    public List<CaseReport> Cases { get; init; } = [];

    /// <summary><see cref="TurnScore.Error"/> of a turn that was skipped because an earlier turn of the conversation errored.</summary>
    public const string NotRun = "not run";

    /// <summary>
    /// Recomputes every roll-up (summary, per surface, per category, per replicate, spend) from
    /// the recorded per-turn scores. Used when a summary definition changes, so an existing run
    /// can be re-read without paying for it again.
    /// </summary>
    public EvalRunReport Resummarise()
    {
        var flat = Cases.SelectMany(c => c.Runs.Select(r => (Case: c, Run: r))).ToList();
        var summary = EvalSummary.From(flat);
        return this with
        {
            Summary = summary,
            BySurface = flat.GroupBy(x => x.Case.Surface.ToString().ToLowerInvariant()).ToDictionary(g => g.Key, g => EvalSummary.From(g)),
            ByCategory = flat.GroupBy(x => x.Case.Category).ToDictionary(g => g.Key, g => EvalSummary.From(g)),
            Replicates = Repeat > 1 ? [.. Enumerable.Range(1, Repeat).Select(r => EvalSummary.From(flat.Where(x => x.Run.Replicate == r)))] : [],
            Spend = Spend with { AgentUsd = summary.CostUsd, TotalUsd = summary.CostUsd is { } a && Spend.JudgeUsd is { } j ? a + j : null },
        };
    }

    /// <summary>Records <see cref="NoiseFloor"/> from a second run of the same code.</summary>
    public EvalRunReport WithNoiseFrom(EvalRunReport sameCodeRun)
    {
        var floor = new Dictionary<string, double>();
        foreach (var m in EvalMetric.All)
            if (m.Value(Summary) is { } a && m.Value(sameCodeRun.Summary) is { } b)
                floor[m.Key] = Math.Round(Math.Abs(a - b), 6);
        return this with { NoiseFloor = floor };
    }

    public static EvalRunReport Load(string path) =>
        JsonSerializer.Deserialize<EvalRunReport>(File.ReadAllText(path), EvalSuite.Json) ?? throw new InvalidOperationException($"Empty eval report: {path}");

    public void Save(string path) => File.WriteAllText(path, JsonSerializer.Serialize(this, EvalSuite.Json) + "\n");
}

public sealed record EvalSpend
{
    public double? AgentUsd { get; init; }
    public double? JudgeUsd { get; init; }
    public double? TotalUsd { get; init; }
    public long JudgeInputTokens { get; init; }
    public long JudgeOutputTokens { get; init; }
    public string Note { get; init; } = "";
}

public sealed record CaseReport
{
    public string Id { get; init; } = "";
    public EvalSurface Surface { get; init; }
    public string Category { get; init; } = "";
    public List<string> Tags { get; init; } = [];
    public string Source { get; init; } = "";
    public string Continuity { get; init; } = "Both";
    public List<CaseRunReport> Runs { get; init; } = [];
}

public sealed record CaseRunReport
{
    public int Replicate { get; init; }
    public bool Pass { get; init; }
    public int? JudgeScore { get; init; }
    public bool? JudgePass { get; init; }
    public string? JudgeReasoning { get; init; }
    public List<TurnScore> Turns { get; init; } = [];
}

/// <summary>Roll-up of the spec 046 outcome metrics over a set of case runs.</summary>
public sealed record EvalSummary
{
    public int Cases { get; init; }
    public int CaseRuns { get; init; }
    public int Turns { get; init; }
    public int Errors { get; init; }
    public double PassRate { get; init; }
    public double TurnPassRate { get; init; }
    public double MeanToolCalls { get; init; }
    public double MedianToolCalls { get; init; }
    public double P90ToolCalls { get; init; }
    public int MaxToolCalls { get; init; }
    public double EmptyResultTurnRate { get; init; }
    public int EntityLookups { get; init; }
    public double? FirstLookupCorrectRate { get; init; }
    public double? FirstLookupTop1Rate { get; init; }
    public double? EntityResolvedRate { get; init; }
    public int RenderExpectedTurns { get; init; }
    public double? RenderWhenExpectedRate { get; init; }
    public int LeakTurns { get; init; }
    public int UnverifiedLinkTurns { get; init; }
    public int UnverifiedLinks { get; init; }
    public int MislabeledLinks { get; init; }
    public int ContinuityFilteredTurns { get; init; }
    public int ContinuityViolationTurns { get; init; }
    public int ContinuityViolations { get; init; }
    public int ContinuityResultLeakTurns { get; init; }
    public int ContinuityResultLeaks { get; init; }
    public int ContinuityArgOverrides { get; init; }
    public int FollowUpTurns { get; init; }
    public double? FollowUpPassRate { get; init; }
    public int Judged { get; init; }
    public double? JudgeMean { get; init; }
    public double? JudgePassRate { get; init; }
    public double? OverSoftBudgetRate { get; init; }
    public int RepeatedCalls { get; init; }

    /// <summary>Playbook (Agent Skills) loads, and the share of turns that made at least one.</summary>
    public int SkillLoads { get; init; }
    public double SkillLoadTurnRate { get; init; }
    public int ErrorResults { get; init; }
    public int BudgetExceededTurns { get; init; }
    public double RawFirstRate { get; init; }
    public int ToolNameEchoTurns { get; init; }
    public long InputTokens { get; init; }
    public long CachedInputTokens { get; init; }
    public long OutputTokens { get; init; }
    public double MeanInputTokensPerTurn { get; init; }
    public double MedianFirstCallInputTokens { get; init; }
    public double MeanModelCallsPerTurn { get; init; }
    public double MedianMs { get; init; }
    public double P90Ms { get; init; }
    public double? CostUsd { get; init; }

    public static EvalSummary From(IEnumerable<(CaseReport Case, CaseRunReport Run)> caseRuns)
    {
        var runs = caseRuns.ToList();
        var turns = runs.SelectMany(r => r.Run.Turns.Select(t => (r.Case, r.Run, Turn: t))).ToList();
        if (turns.Count == 0)
            return new EvalSummary();

        var calls = turns.Select(t => (double)t.Turn.ToolCalls).Order().ToList();
        var entities = turns.SelectMany(t => t.Turn.Entities).ToList();
        var lookups = entities.Where(e => e.FirstLookupHit is not null).ToList();
        var renderTurns = turns.Where(t => t.Turn.RenderExpect == "required").ToList();
        var filtered = turns.Where(t => t.Case.Continuity != "Both").ToList();
        var followUps = turns.Where(t => t.Turn.Turn > 1).ToList();
        var judged = runs.Where(r => r.Run.JudgeScore is not null).ToList();
        var budgeted = turns.Where(t => t.Turn.OverSoftBudget is not null).ToList();
        var withTools = turns.Where(t => t.Turn.ToolSequence.Count > 0).ToList();
        var firstCalls = turns.Where(t => t.Turn.Turn == 1 && t.Turn.FirstCallInputTokens > 0).Select(t => (double)t.Turn.FirstCallInputTokens).Order().ToList();
        var ms = turns.Select(t => (double)t.Turn.Ms).Order().ToList();
        // A turn that never ran (an earlier turn errored) spent nothing; only a turn that ran on an unpriced model makes the total unknown.
        var costs = turns.Where(t => t.Turn.Error != EvalRunReport.NotRun).Select(t => t.Turn.CostUsd).ToList();

        return new EvalSummary
        {
            Cases = runs.Select(r => r.Case.Id).Distinct().Count(),
            CaseRuns = runs.Count,
            Turns = turns.Count,
            Errors = turns.Count(t => t.Turn.Error is not null),
            PassRate = Rate(runs, r => r.Run.Pass)!.Value,
            TurnPassRate = Rate(turns, t => t.Turn.Pass)!.Value,
            MeanToolCalls = calls.Average(),
            MedianToolCalls = Percentile(calls, 0.5),
            P90ToolCalls = Percentile(calls, 0.9),
            MaxToolCalls = (int)calls[^1],
            EmptyResultTurnRate = Rate(turns, t => t.Turn.EmptyResults > 0)!.Value,
            EntityLookups = lookups.Count,
            FirstLookupCorrectRate = Rate(lookups, e => e.FirstLookupHit == true),
            FirstLookupTop1Rate = Rate(lookups, e => e.FirstLookupTop1 == true),
            EntityResolvedRate = Rate(entities, e => e.Resolved),
            RenderExpectedTurns = renderTurns.Count,
            RenderWhenExpectedRate = Rate(renderTurns, t => t.Turn.RenderOk == true),
            LeakTurns = turns.Count(t => t.Turn.Leaks.Count > 0),
            UnverifiedLinkTurns = turns.Count(t => t.Turn.UnverifiedLinks.Count > 0),
            UnverifiedLinks = turns.Sum(t => t.Turn.UnverifiedLinks.Count),
            MislabeledLinks = turns.Sum(t => t.Turn.MislabeledLinks.Count),
            ContinuityFilteredTurns = filtered.Count,
            ContinuityViolationTurns = filtered.Count(t => t.Turn.ContinuityViolationIds.Count > 0),
            ContinuityViolations = filtered.Sum(t => t.Turn.ContinuityViolationIds.Count),
            ContinuityResultLeakTurns = filtered.Count(t => t.Turn.ContinuityResultLeaks > 0),
            ContinuityResultLeaks = filtered.Sum(t => t.Turn.ContinuityResultLeaks),
            ContinuityArgOverrides = filtered.Sum(t => t.Turn.ContinuityArgOverrides),
            FollowUpTurns = followUps.Count,
            FollowUpPassRate = Rate(followUps, t => t.Turn.Pass),
            Judged = judged.Count,
            JudgeMean = judged.Count == 0 ? null : judged.Average(r => (double)r.Run.JudgeScore!.Value),
            JudgePassRate = Rate(judged, r => r.Run.JudgePass == true),
            OverSoftBudgetRate = Rate(budgeted, t => t.Turn.OverSoftBudget == true),
            RepeatedCalls = turns.Sum(t => t.Turn.RepeatedCalls),
            SkillLoads = turns.Sum(t => t.Turn.SkillLoads),
            SkillLoadTurnRate = Rate(turns, t => t.Turn.SkillLoads > 0)!.Value,
            ErrorResults = turns.Sum(t => t.Turn.ErrorResults),
            BudgetExceededTurns = turns.Count(t => t.Turn.BudgetExceeded),
            RawFirstRate = Rate(withTools, t => t.Turn.FirstToolFamily == "raw") ?? 0,
            ToolNameEchoTurns = turns.Count(t => t.Turn.ToolNameEchoes.Count > 0),
            InputTokens = turns.Sum(t => t.Turn.InputTokens + t.Turn.AuxInputTokens),
            CachedInputTokens = turns.Sum(t => t.Turn.CachedInputTokens),
            OutputTokens = turns.Sum(t => t.Turn.OutputTokens + t.Turn.AuxOutputTokens),
            MeanInputTokensPerTurn = turns.Average(t => (double)(t.Turn.InputTokens + t.Turn.AuxInputTokens)),
            MedianFirstCallInputTokens = firstCalls.Count == 0 ? 0 : Percentile(firstCalls, 0.5),
            MeanModelCallsPerTurn = turns.Average(t => (double)t.Turn.ModelCalls),
            MedianMs = Percentile(ms, 0.5),
            P90Ms = Percentile(ms, 0.9),
            CostUsd = costs.Any(c => c is null) ? null : costs.Sum(c => c!.Value),
        };
    }

    static double? Rate<T>(IReadOnlyCollection<T> items, Func<T, bool> predicate) => items.Count == 0 ? null : (double)items.Count(predicate) / items.Count;

    /// <summary>Nearest-rank percentile over an ascending list.</summary>
    public static double Percentile(IReadOnlyList<double> sorted, double p)
    {
        if (sorted.Count == 0)
            return 0;
        var rank = (int)Math.Ceiling(p * sorted.Count);
        return sorted[Math.Clamp(rank - 1, 0, sorted.Count - 1)];
    }
}

/// <summary>A headline metric: how to read it off a summary, which direction is better, and the spec 046 target.</summary>
public sealed record EvalMetric(string Key, string Label, Func<EvalSummary, double?> Value, bool HigherIsBetter, string Format, string? Target = null, Func<double, bool>? Met = null)
{
    /// <summary>Success criteria from specs/046-agent-answer-quality/spec.md, plus supporting diagnostics.</summary>
    public static readonly IReadOnlyList<EvalMetric> All =
    [
        new("passRate", "Cases passing all assertions", s => s.PassRate, true, "P0"),
        new("medianToolCalls", "Tool calls / turn — median", s => s.MedianToolCalls, false, "0.#", "≤ 3", v => v <= 3),
        new("p90ToolCalls", "Tool calls / turn — p90", s => s.P90ToolCalls, false, "0.#", "≤ 6", v => v <= 6),
        new("maxToolCalls", "Tool calls / turn — max (hard budget: Ask 15, Copilot 10)", s => s.MaxToolCalls, false, "0"),
        new("emptyResultTurnRate", "Turns with ≥ 1 empty tool result", s => s.EmptyResultTurnRate, false, "P0", "≤ 10%", v => v <= 0.10),
        new("firstLookupCorrectRate", "Correct entity on first lookup", s => s.FirstLookupCorrectRate, true, "P0", "≥ 95%", v => v >= 0.95),
        new("firstLookupTop1Rate", "…and ranked first in that result", s => s.FirstLookupTop1Rate, true, "P0"),
        new("renderWhenExpectedRate", "Render when expected", s => s.RenderWhenExpectedRate, true, "P0", "≥ 95%", v => v >= 0.95),
        new("leakTurns", "Turns leaking protocol / envelope text", s => s.LeakTurns, false, "0", "0", v => v == 0),
        new("unverifiedLinkTurns", "Turns with unverified links / pageIds", s => s.UnverifiedLinkTurns, false, "0", "0", v => v == 0),
        new("mislabeledLinks", "Entity links pointing at the wrong pageId (heuristic)", s => s.MislabeledLinks, false, "0"),
        // Turn counts, not id counts: one chart with 150 references would otherwise swamp the metric.
        new("continuityViolationTurns", "Filtered turns citing opposite-continuity entities", s => s.ContinuityViolationTurns, false, "0", "0", v => v == 0),
        new("continuityResultLeakTurns", "Filtered turns where tools returned opposite-continuity entities", s => s.ContinuityResultLeakTurns, false, "0"),
        new("followUpPassRate", "Follow-up turns passing", s => s.FollowUpPassRate, true, "P0"),
        new("judgeMean", "LLM judge mean (1–5)", s => s.JudgeMean, true, "0.00", "no regression"),
        new("medianFirstCallInputTokens", "Prompt + tool-schema tokens / call (median first call)", s => s.MedianFirstCallInputTokens, false, "N0", "−40% vs baseline"),
        new("meanInputTokensPerTurn", "Input tokens / turn — mean", s => s.MeanInputTokensPerTurn, false, "N0"),
        // Model round trips: a playbook load and the (former) empty reply after a render each cost one.
        new("meanModelCallsPerTurn", "Model calls / turn — mean", s => s.MeanModelCallsPerTurn, false, "0.00"),
        // Not counted as tool calls above (instructions, not data); listed so their cost is visible.
        new("skillLoadTurnRate", "Turns that loaded a playbook (load_skill)", s => s.SkillLoadTurnRate, false, "P0"),
        new("overSoftBudgetRate", "Turns over their soft call budget", s => s.OverSoftBudgetRate, false, "P0"),
        new("repeatedCalls", "Repeated identical tool calls", s => s.RepeatedCalls, false, "0"),
        new("rawFirstRate", "Turns whose first tool is a raw-pages tool", s => s.RawFirstRate, false, "P0"),
        new("errorResults", "Tool calls that errored", s => s.ErrorResults, false, "0"),
        new("medianMs", "Latency / turn — median (ms)", s => s.MedianMs, false, "N0"),
        new("p90Ms", "Latency / turn — p90 (ms)", s => s.P90Ms, false, "N0"),
        // Per conversation, so runs with different replicate counts or case filters compare like for like.
        new("costPerConversationUsd", "Estimated agent spend / conversation (USD)", s => s.CostUsd is { } c && s.CaseRuns > 0 ? c / s.CaseRuns : null, false, "0.0000"),
    ];

    public string Fmt(double? v) => v is null ? "n/a" : v.Value.ToString(Format, CultureInfo.InvariantCulture);
}

public static class EvalReportWriter
{
    /// <summary>The human-readable summary (<c>summary.md</c>).</summary>
    public static string Markdown(EvalRunReport r)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# Agent eval run — {r.Label}");
        sb.AppendLine();
        sb.AppendLine($"- **Run**: `{r.RunId}` · {r.StartedUtc:yyyy-MM-dd HH:mm} UTC · {r.DurationSeconds:0}s wall");
        sb.AppendLine($"- **Code**: `{r.GitSha ?? "unknown"}` on `{r.GitBranch ?? "unknown"}`{(r.GitDirty ? " (+ uncommitted changes)" : "")}");
        sb.AppendLine($"- **Suite**: golden set v{r.SuiteVersion} — {r.Summary.Cases} cases, {r.Summary.Turns / Math.Max(1, r.Repeat)} turns, × {r.Repeat} replicate(s)");
        sb.AppendLine(
            $"- **Model**: `{r.Model}` · effort Ask=`{Show(r.AskReasoningEffort)}` Copilot=`{Show(r.CopilotReasoningEffort)}` · tier `{Show(r.ServiceTier)}` · classifier `{r.ClassifierModel}` · judge `{r.JudgeModel}`"
        );
        sb.AppendLine($"- **MongoDB MCP read tools**: {(r.McpEnabled ? "registered, guarded (opt-in; production default is off)" : "not registered (production default, ADR-014)")}");
        sb.AppendLine($"- **Spend (estimate)**: agent {Usd(r.Spend.AgentUsd)} + judge {Usd(r.Spend.JudgeUsd)} = **{Usd(r.Spend.TotalUsd)}**. {r.Spend.Note}");
        sb.AppendLine();

        sb.AppendLine("## Success criteria");
        sb.AppendLine();
        var surfaces = r.BySurface.Keys.Order().ToList();
        sb.AppendLine($"| Metric | Target | All | {string.Join(" | ", surfaces)} |{(r.Replicates.Count > 1 ? " Replicate range |" : "")}");
        sb.AppendLine($"| --- | --- | --- | {string.Join(" | ", surfaces.Select(_ => "---"))} |{(r.Replicates.Count > 1 ? " --- |" : "")}");
        foreach (var m in EvalMetric.All)
        {
            var v = m.Value(r.Summary);
            var met =
                v is null || m.Met is null ? ""
                : m.Met(v.Value) ? " ✅"
                : " ❌";
            var range = "";
            if (r.Replicates.Count > 1)
            {
                var vals = r.Replicates.Select(m.Value).OfType<double>().ToList();
                range = vals.Count == 0 ? " n/a |" : $" {m.Fmt(vals.Min())} – {m.Fmt(vals.Max())} |";
            }
            sb.AppendLine($"| {m.Label} | {m.Target ?? ""} | **{m.Fmt(v)}**{met} | {string.Join(" | ", surfaces.Select(s => m.Fmt(m.Value(r.BySurface[s]))))} |{range}");
        }
        sb.AppendLine();
        sb.AppendLine(
            $"Counts: {r.Summary.EntityLookups} entity lookups scored, {r.Summary.RenderExpectedTurns} render-expected turns, {r.Summary.ContinuityFilteredTurns} continuity-filtered turns, "
                + $"{r.Summary.FollowUpTurns} follow-up turns, {r.Summary.Judged} judged conversations, {r.Summary.Errors} errored turns, {r.Summary.BudgetExceededTurns} turns hit the hard tool budget."
        );
        sb.AppendLine();

        var allTurns = r.Cases.SelectMany(c => c.Runs).SelectMany(x => x.Turns).ToList();
        var guardrailEvents = allTurns.SelectMany(t => t.GuardrailEvents).GroupBy(kv => kv.Key).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).ToList();
        if (guardrailEvents.Count > 0)
        {
            sb.AppendLine("## Guardrail interventions");
            sb.AppendLine();
            sb.AppendLine(
                "What the server-side hooks (ADR-014) did. The metrics above are measured after these interventions — this is how often the model needed correcting to get there. Informational `allowed` / `soft_threshold` outcomes are listed too."
            );
            sb.AppendLine();
            sb.AppendLine("| Guardrail : outcome | Turns | Share of turns | Events |");
            sb.AppendLine("| --- | --- | --- | --- |");
            foreach (var g in guardrailEvents)
                sb.AppendLine($"| `{g.Key}` | {g.Count()} | {(double)g.Count() / Math.Max(1, allTurns.Count):P0} | {g.Sum(kv => kv.Value)} |");
            sb.AppendLine();
        }

        var emptyByTool = allTurns.SelectMany(t => t.EmptyResultTools).GroupBy(n => n).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).ToList();
        if (emptyByTool.Count > 0)
        {
            sb.AppendLine("## Empty results by tool");
            sb.AppendLine();
            sb.AppendLine("| Tool | Empty results | Turns affected |");
            sb.AppendLine("| --- | --- | --- |");
            foreach (var g in emptyByTool)
                sb.AppendLine($"| `{g.Key}` | {g.Count()} | {allTurns.Count(t => t.EmptyResultTools.Contains(g.Key))} |");
            sb.AppendLine();
        }

        sb.AppendLine("## By category");
        sb.AppendLine();
        sb.AppendLine("| Category | Cases | Pass | Median calls | p90 calls | Empty-result turns | First-lookup correct | Render ok | Judge |");
        sb.AppendLine("| --- | --- | --- | --- | --- | --- | --- | --- | --- |");
        foreach (var (cat, s) in r.ByCategory.OrderBy(kv => kv.Key))
            sb.AppendLine(
                $"| {cat} | {s.Cases} | {s.PassRate:P0} | {s.MedianToolCalls:0.#} | {s.P90ToolCalls:0.#} | {s.EmptyResultTurnRate:P0} | {Pct(s.FirstLookupCorrectRate)} | {Pct(s.RenderWhenExpectedRate)} | {(s.JudgeMean is { } j ? j.ToString("0.00", CultureInfo.InvariantCulture) : "n/a")} |"
            );
        sb.AppendLine();

        sb.AppendLine("## Per case");
        sb.AppendLine();
        sb.AppendLine(
            "Calls = server-side tool calls per turn (replicates separated by `/`, turns by `,`). ⚠ flags: E empty result, L leak, U unverified link, M mislabeled link, C continuity violation, R repeated call, B over soft budget."
        );
        sb.AppendLine();
        sb.AppendLine("| Case | Pass | Calls | First lookup | Render | Flags | Judge | Tokens in | ms |");
        sb.AppendLine("| --- | --- | --- | --- | --- | --- | --- | --- | --- |");
        foreach (var c in r.Cases)
        {
            var turns = c.Runs.SelectMany(x => x.Turns).ToList();
            var lookups = turns.SelectMany(t => t.Entities).Where(e => e.FirstLookupHit is not null).ToList();
            var renders = turns.Where(t => t.RenderExpect == "required").ToList();
            var flags = string.Concat(
                turns.Any(t => t.EmptyResults > 0) ? "E" : "",
                turns.Any(t => t.Leaks.Count > 0) ? "L" : "",
                turns.Any(t => t.UnverifiedLinks.Count > 0) ? "U" : "",
                turns.Any(t => t.MislabeledLinks.Count > 0) ? "M" : "",
                turns.Any(t => t.ContinuityViolationIds.Count > 0) ? "C" : "",
                turns.Any(t => t.RepeatedCalls > 0) ? "R" : "",
                turns.Any(t => t.OverSoftBudget == true) ? "B" : ""
            );
            var judge = c.Runs.Where(x => x.JudgeScore is not null).Select(x => (double)x.JudgeScore!.Value).ToList();
            sb.AppendLine(
                $"| `{c.Id}` | {c.Runs.Count(x => x.Pass)}/{c.Runs.Count} | {string.Join(" / ", c.Runs.Select(x => string.Join(",", x.Turns.Select(t => t.ToolCalls))))} | "
                    + $"{(lookups.Count == 0 ? "–" : $"{lookups.Count(e => e.FirstLookupHit == true)}/{lookups.Count}")} | {(renders.Count == 0 ? "–" : $"{renders.Count(t => t.RenderOk == true)}/{renders.Count}")} | {flags} | "
                    + $"{(judge.Count == 0 ? "–" : judge.Average().ToString("0.0", CultureInfo.InvariantCulture))} | {(turns.Count == 0 ? 0 : turns.Sum(t => t.InputTokens) / Math.Max(1, c.Runs.Count)):N0} | {(turns.Count == 0 ? 0 : turns.Sum(t => t.Ms) / Math.Max(1, c.Runs.Count)):N0} |"
            );
        }
        sb.AppendLine();

        var failing = r.Cases.Where(c => c.Runs.Any(x => !x.Pass)).ToList();
        if (failing.Count > 0)
        {
            sb.AppendLine("## Failures");
            sb.AppendLine();
            foreach (var c in failing)
            {
                var reasons = c.Runs.SelectMany(x => x.Turns.SelectMany(t => t.Failures.Select(f => $"turn {t.Turn}: {f}"))).GroupBy(f => f).OrderByDescending(g => g.Count()).Take(6);
                sb.AppendLine($"- `{c.Id}` — " + string.Join("; ", reasons.Select(g => g.Count() > 1 ? $"{g.Key} (×{g.Count()})" : g.Key)));
            }
            sb.AppendLine();
        }

        sb.AppendLine("## Parity notes");
        sb.AppendLine();
        sb.AppendLine(
            "The agents are the production `AskAIAgent.Build()` / `CopilotAgent.Build()` instances resolved from the real ApiService `Program` (in-process TestServer), driven over the AG-UI wire with `AGUIChatClient`. Differences from a production deployment:"
        );
        sb.AppendLine();
        foreach (var n in r.ParityNotes)
            sb.AppendLine($"- {n}");
        return sb.ToString();

        static string Show(string s) => s.Length == 0 ? "model default" : s;
        static string Pct(double? v) => v is null ? "n/a" : v.Value.ToString("P0", CultureInfo.InvariantCulture);
    }

    public static string Usd(double? v) => v is null ? "n/a" : "$" + v.Value.ToString("0.000", CultureInfo.InvariantCulture);
}

/// <summary>Diff of two eval runs (baseline vs candidate) — the gate other tracks use (spec 046).</summary>
public static class EvalComparison
{
    public sealed record MetricDelta(EvalMetric Metric, double? Baseline, double? Candidate, string Verdict);

    public sealed record CaseDelta(string Id, double? BaselinePass, double? CandidatePass, double? BaselineCalls, double? CandidateCalls, List<string> NewFailures);

    public sealed record Result(List<MetricDelta> Metrics, List<CaseDelta> Regressions, List<CaseDelta> Fixes, List<CaseDelta> CallChanges, List<string> OnlyInBaseline, List<string> OnlyInCandidate);

    public const string Better = "better";
    public const string Worse = "worse";
    public const string Same = "same";
    public const string Noise = "within noise";

    public static Result Compare(EvalRunReport baseline, EvalRunReport candidate)
    {
        var metrics = new List<MetricDelta>();
        foreach (var m in EvalMetric.All)
        {
            var b = m.Value(baseline.Summary);
            var c = m.Value(candidate.Summary);
            metrics.Add(new MetricDelta(m, b, c, Verdict(m, b, c, baseline)));
        }

        var baseCases = baseline.Cases.ToDictionary(c => c.Id);
        var candCases = candidate.Cases.ToDictionary(c => c.Id);
        var deltas = new List<CaseDelta>();
        foreach (var id in baseCases.Keys.Intersect(candCases.Keys))
        {
            var b = baseCases[id];
            var c = candCases[id];
            var baseFailures = b.Runs.SelectMany(r => r.Turns.SelectMany(t => t.Failures.Select(f => $"turn {t.Turn}: {f}"))).ToHashSet();
            var newFailures = c.Runs.SelectMany(r => r.Turns.SelectMany(t => t.Failures.Select(f => $"turn {t.Turn}: {f}"))).Distinct().Where(f => !baseFailures.Contains(f)).ToList();
            deltas.Add(new CaseDelta(id, PassRate(b), PassRate(c), MeanCalls(b), MeanCalls(c), newFailures));
        }

        return new Result(
            metrics,
            [.. deltas.Where(d => d.CandidatePass < d.BaselinePass).OrderBy(d => d.CandidatePass - d.BaselinePass)],
            [.. deltas.Where(d => d.CandidatePass > d.BaselinePass).OrderByDescending(d => d.CandidatePass - d.BaselinePass)],
            [
                .. deltas
                    .Where(d => d.BaselineCalls is not null && d.CandidateCalls is not null && Math.Abs(d.CandidateCalls.Value - d.BaselineCalls.Value) >= 1)
                    .OrderBy(d => d.CandidateCalls - d.BaselineCalls),
            ],
            [.. baseCases.Keys.Except(candCases.Keys).Order()],
            [.. candCases.Keys.Except(baseCases.Keys).Order()]
        );

        static double? PassRate(CaseReport c) => c.Runs.Count == 0 ? null : (double)c.Runs.Count(r => r.Pass) / c.Runs.Count;
        static double? MeanCalls(CaseReport c) => c.Runs.Count == 0 ? null : c.Runs.Average(r => (double)r.Turns.Sum(t => t.ToolCalls));
    }

    /// <summary>A case-level pass-rate change this large is unlikely to be one unlucky replicate.</summary>
    public const double StrongCaseChange = 0.5;

    /// <summary>
    /// The band inside which a change in <paramref name="m"/> says nothing: the larger of the
    /// spread between the baseline's own replicates and its measured A/A noise floor.
    /// </summary>
    public static double NoiseBand(EvalMetric m, EvalRunReport baseline)
    {
        var vals = baseline.Replicates.Select(m.Value).OfType<double>().ToList();
        var spread = vals.Count > 1 ? vals.Max() - vals.Min() : 0;
        return Math.Max(spread, baseline.NoiseFloor.GetValueOrDefault(m.Key));
    }

    static string Verdict(EvalMetric m, double? b, double? c, EvalRunReport baseline)
    {
        if (b is null || c is null)
            return "n/a";
        var delta = c.Value - b.Value;
        if (Math.Abs(delta) < 1e-9)
            return Same;
        if (Math.Abs(delta) <= NoiseBand(m, baseline) + 1e-9)
            return Noise;
        return delta > 0 == m.HigherIsBetter ? Better : Worse;
    }

    public static string Markdown(EvalRunReport baseline, EvalRunReport candidate)
    {
        var r = Compare(baseline, candidate);
        var sb = new StringBuilder();
        sb.AppendLine($"# Eval comparison — {candidate.Label} vs {baseline.Label}");
        sb.AppendLine();
        sb.AppendLine($"- **Baseline**: `{baseline.RunId}` · `{baseline.GitSha}` on `{baseline.GitBranch}` · {baseline.Model} · suite v{baseline.SuiteVersion} × {baseline.Repeat}");
        sb.AppendLine(
            $"- **Candidate**: `{candidate.RunId}` · `{candidate.GitSha}` on `{candidate.GitBranch}`{(candidate.GitDirty ? " (+ uncommitted changes)" : "")} · {candidate.Model} · suite v{candidate.SuiteVersion} × {candidate.Repeat}"
        );
        if (baseline.SuiteVersion != candidate.SuiteVersion)
            sb.AppendLine($"- ⚠ Golden-set versions differ (v{baseline.SuiteVersion} vs v{candidate.SuiteVersion}) — summary metrics are not like-for-like.");
        if (baseline.Model != candidate.Model)
            sb.AppendLine($"- ⚠ Models differ ({baseline.Model} vs {candidate.Model}).");
        if (baseline.McpEnabled != candidate.McpEnabled)
            sb.AppendLine($"- ⚠ MongoDB MCP tools: baseline {(baseline.McpEnabled ? "on" : "off")}, candidate {(candidate.McpEnabled ? "on" : "off")}.");
        sb.AppendLine();

        var worse = r.Metrics.Count(m => m.Verdict == Worse);
        var better = r.Metrics.Count(m => m.Verdict == Better);
        var strongRegressions = r.Regressions.Count(d => d.BaselinePass - d.CandidatePass >= StrongCaseChange);
        var strongFixes = r.Fixes.Count(d => d.CandidatePass - d.BaselinePass >= StrongCaseChange);
        sb.AppendLine(
            $"**{better} metric(s) better, {worse} worse beyond noise. Cases: {strongFixes} clearly fixed, {strongRegressions} clearly regressed (pass rate moved ≥ {StrongCaseChange:P0}); "
                + $"{r.Fixes.Count - strongFixes} up and {r.Regressions.Count - strongRegressions} down by less, which a single replicate can cause.**"
        );
        sb.AppendLine();
        sb.AppendLine("| Metric | Target | Baseline | Candidate | Δ | Verdict |");
        sb.AppendLine("| --- | --- | --- | --- | --- | --- |");
        foreach (var d in r.Metrics)
        {
            var delta = d.Baseline is null || d.Candidate is null ? "" : Signed(d.Metric, d.Candidate.Value - d.Baseline.Value);
            var icon = d.Verdict switch
            {
                Better => "✅ better",
                Worse => "❌ worse",
                Noise => "≈ within noise",
                Same => "=",
                _ => d.Verdict,
            };
            sb.AppendLine($"| {d.Metric.Label} | {d.Metric.Target ?? ""} | {d.Metric.Fmt(d.Baseline)} | {d.Metric.Fmt(d.Candidate)} | {delta} | {icon} |");
        }
        sb.AppendLine();
        sb.AppendLine(
            baseline.NoiseFloor.Count > 0
                ? "\"Within noise\" = the change is no larger than what the baseline itself showed without any code change: the spread between its replicates, or the difference between two full runs of the same code, whichever is larger."
            : baseline.Replicates.Count > 1 ? $"\"Within noise\" = the change is no larger than the spread between the baseline's own {baseline.Replicates.Count} replicates."
            : "The baseline has a single replicate, so run-to-run noise is unknown — treat small deltas with care (re-run with `EVAL_REPEAT=3`)."
        );
        sb.AppendLine();

        Section("Regressions (pass rate dropped)", r.Regressions, true);
        Section("Fixes (pass rate rose)", r.Fixes, false);

        if (r.CallChanges.Count > 0)
        {
            sb.AppendLine("## Tool-call changes (≥ 1 call per conversation)");
            sb.AppendLine();
            sb.AppendLine("| Case | Baseline calls | Candidate calls | Δ |");
            sb.AppendLine("| --- | --- | --- | --- |");
            foreach (var d in r.CallChanges)
                sb.AppendLine($"| `{d.Id}` | {d.BaselineCalls:0.#} | {d.CandidateCalls:0.#} | {d.CandidateCalls - d.BaselineCalls:+0.#;-0.#} |");
            sb.AppendLine();
        }
        if (r.OnlyInBaseline.Count > 0)
            sb.AppendLine($"Only in baseline: {string.Join(", ", r.OnlyInBaseline.Select(i => $"`{i}`"))}\n");
        if (r.OnlyInCandidate.Count > 0)
            sb.AppendLine($"Only in candidate: {string.Join(", ", r.OnlyInCandidate.Select(i => $"`{i}`"))}\n");
        return sb.ToString();

        void Section(string title, List<CaseDelta> items, bool showFailures)
        {
            if (items.Count == 0)
                return;
            sb.AppendLine($"## {title}");
            sb.AppendLine();
            foreach (var d in items)
            {
                sb.Append($"- `{d.Id}`: {d.BaselinePass:P0} → {d.CandidatePass:P0}");
                if (showFailures && d.NewFailures.Count > 0)
                    sb.Append(" — " + string.Join("; ", d.NewFailures.Take(4)));
                sb.AppendLine();
            }
            sb.AppendLine();
        }

        static string Signed(EvalMetric m, double delta)
        {
            var abs = Math.Abs(delta).ToString(m.Format.StartsWith('P') ? "0.#%" : m.Format, CultureInfo.InvariantCulture);
            return (
                    delta > 0 ? "+"
                    : delta < 0 ? "−"
                    : ""
                ) + abs;
        }
    }
}
