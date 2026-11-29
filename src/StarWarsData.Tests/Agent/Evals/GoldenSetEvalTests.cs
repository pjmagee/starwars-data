using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using StarWarsData.Services.AI;
using StarWarsData.Tests.Infrastructure;
using StarWarsData.Tests.Infrastructure.Evals;

namespace StarWarsData.Tests.Agent.Evals;

/// <summary>
/// The spec 046 (FR-7) golden-set eval suite: real, anonymised <c>/ask</c> questions plus Copilot
/// page-control conversations, driven through the production ApiService in-process
/// (<see cref="EvalHost"/>) and scored on outcomes (<see cref="EvalScoring"/>).
/// <para>
/// Costs real OpenAI tokens and reads <c>starwars-dev</c> — Agent tier only, never Unit/CI.
/// Requires <c>STARWARS_OPENAI_KEY</c> and <c>MDB_MCP_CONNECTION_STRING</c>; <c>npx</c> on PATH
/// gives full parity (MongoDB MCP tools).
/// </para>
/// <para>Knobs (all optional environment variables):</para>
/// <list type="bullet">
/// <item><c>EVAL_LABEL</c> — name of the run (default <c>run</c>), used in the output folder and reports.</item>
/// <item><c>EVAL_CASES</c> — comma-separated filters: case-id substring / <c>*</c> glob, <c>tag:x</c>, <c>category:x</c>, <c>surface:ask|copilot</c>.</item>
/// <item><c>EVAL_REPEAT</c> — replicates per case (default 1; 3 measures run-to-run noise).</item>
/// <item><c>EVAL_PARALLELISM</c> — concurrent conversations (default 4).</item>
/// <item><c>EVAL_OUTPUT_DIR</c> — results root (default <c>&lt;repo&gt;/eval-results</c>, gitignored).</item>
/// <item><c>EVAL_BASELINE</c> — a <c>results.json</c> to diff against (default <c>specs/046-agent-answer-quality/eval-baseline.json</c>); <c>off</c> disables.</item>
/// <item><c>EVAL_GATE=1</c> — fail the test when a case regresses or a headline metric is worse than the baseline.</item>
/// <item><c>EVAL_JUDGE=off</c> — skip the LLM judge.</item>
/// <item><c>EVAL_SUITE</c> — alternative golden-set file.</item>
/// <item><c>EVAL_MCP</c> (<c>off</c> | url), <c>EVAL_REQUIRE_MCP=1</c>, <c>EVAL_MONGO_READ_TOOLS=1</c>, <c>EVAL_DATABASE</c>, <c>EVAL_VERBOSE=1</c> — see <see cref="EvalHost"/>.</item>
/// <item><c>EVAL_PLAYBOOKS</c> (<c>inline</c> | <c>skills</c> | <c>off</c>), or <c>EVAL_ASK_PLAYBOOKS</c> / <c>EVAL_COPILOT_PLAYBOOKS</c> for one agent — how the agents get their playbooks (ADR-015).</item>
/// <item><c>EVAL_MODEL</c>, <c>EVAL_REASONING_EFFORT</c>, <c>EVAL_SERVICE_TIER</c>, <c>EVAL_EVALUATOR_MODEL</c>, <c>EVAL_PRICES</c> — see <see cref="EvalMetrics"/> / <see cref="EvalPricing"/>.</item>
/// </list>
/// Output: <c>results.json</c> (machine-readable), <c>summary.md</c>, <c>transcripts.jsonl</c>
/// and — when a baseline is available — <c>comparison.md</c>.
/// </summary>
[TestClass]
[TestCategory(TestTiers.Agent)]
public class GoldenSetEvalTests
{
    const string DefaultBaseline = "specs/046-agent-answer-quality/eval-baseline.json";

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [Timeout(3 * 60 * 60 * 1000)]
    public async Task RunGoldenSet()
    {
        var ct = TestContext.CancellationToken;
        var suite = EvalSuite.Load(PathEnv("EVAL_SUITE"));
        var cases = Filter(suite.Cases, Env("EVAL_CASES"));
        Assert.IsNotEmpty(cases, $"EVAL_CASES='{Env("EVAL_CASES")}' matched no cases");
        var repeat = Math.Max(1, int.TryParse(Env("EVAL_REPEAT"), out var rep) ? rep : 1);
        var parallelism = Math.Max(1, int.TryParse(Env("EVAL_PARALLELISM"), out var par) ? par : 4);
        var label = Env("EVAL_LABEL") ?? "run";
        var started = DateTime.UtcNow;
        var runId = $"{started:yyyyMMdd-HHmmss}-{Slug(label)}";
        var repoRoot = RepoRoot();
        var outDir = Path.Combine(PathEnv("EVAL_OUTPUT_DIR") ?? Path.Combine(repoRoot, "eval-results"), runId);
        Directory.CreateDirectory(outDir);
        // Captured before the run: this is the code the binaries under test were built from.
        var (sha, branch, dirty) = GitInfo(repoRoot);

        await using var host = await EvalHost.StartAsync(ct);
        var runner = new EvalRunner(host);

        var judgeUsage = new EvalMetrics.UsageAccumulator();
        EvaluatorAgent? judge =
            Env("EVAL_JUDGE")?.ToLowerInvariant() == "off"
                ? null
                : new EvaluatorAgent(
                    new ChatClientBuilder(host.OpenAiClient.GetResponsesClient().AsIChatClient(EvalMetrics.EvaluatorModel))
                        .Use(c => new ServiceTierChatClient(c, EvalMetrics.ServiceTier))
                        .Use(judgeUsage.Middleware)
                        .Build()
                );

        Console.WriteLine($"[EVALS] {runId}: {cases.Count} case(s) × {repeat} replicate(s), parallelism {parallelism}, model {host.Settings.OpenAiModel}, mcp={host.McpEnabled}");

        var work = cases.SelectMany(c => Enumerable.Range(1, repeat).Select(r => (Case: c, Replicate: r))).ToList();
        var results = new ConcurrentBag<(EvalCase Case, int Replicate, List<TurnTrace> Traces, List<TurnScore> Scores, EvaluationResult? Judge)>();
        var sw = Stopwatch.StartNew();
        var done = 0;

        await Parallel.ForEachAsync(work, new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = ct }, async (item, token) =>
        {
            var traces = await runner.RunCaseAsync(item.Case, $"{runId}/r{item.Replicate}", token);
            var continuity = item.Case.Continuity == "Both" ? null : await runner.ContinuityOfAsync(traces.SelectMany(t => EvalScoring.CitedPageIds(t).Concat(EvalScoring.ResultPageIds(t))), token);
            var scores = EvalScoring.Score(item.Case, traces, continuity);
            // Turns that never ran (an earlier turn errored) count as failed, not as missing.
            for (var i = traces.Count; i < item.Case.Turns.Count; i++)
                scores.Add(
                    new TurnScore
                    {
                        Turn = i + 1,
                        Prompt = item.Case.Turns[i].Prompt,
                        Pass = false,
                        Failures = ["not run: an earlier turn errored"],
                        Error = EvalRunReport.NotRun,
                        CostUsd = 0,
                    }
                );

            EvaluationResult? verdict = null;
            if (judge is not null && traces.Count == item.Case.Turns.Count && traces.All(t => t.Error is null))
            {
                try
                {
                    verdict = await JudgeAsync(judge, item.Case, traces);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[EVALS] judge failed for {item.Case.Id}: {ex.Message}");
                }
            }

            results.Add((item.Case, item.Replicate, traces, scores, verdict));
            var n = Interlocked.Increment(ref done);
            Console.WriteLine(
                $"[EVALS] {n}/{work.Count} {item.Case.Id} r{item.Replicate}: {(scores.All(s => s.Pass) ? "pass" : "FAIL")} calls=[{string.Join(",", scores.Select(s => s.ToolCalls))}] judge={verdict?.Score.ToString() ?? "-"}"
                    + (scores.SelectMany(s => s.Failures).FirstOrDefault() is { } f ? $" — {f}" : "")
            );
        });
        sw.Stop();

        // ── Assemble the report ──────────────────────────────────────────────────────────
        var caseReports = cases
            .Select(c => new CaseReport
            {
                Id = c.Id,
                Surface = c.Surface,
                Category = c.Category,
                Tags = c.Tags,
                Source = c.Source,
                Continuity = c.Continuity,
                Runs =
                [
                    .. results
                        .Where(r => r.Case.Id == c.Id)
                        .OrderBy(r => r.Replicate)
                        .Select(r => new CaseRunReport
                        {
                            Replicate = r.Replicate,
                            Pass = r.Scores.All(s => s.Pass),
                            JudgeScore = r.Judge?.Score,
                            JudgePass = r.Judge?.Pass,
                            JudgeReasoning = r.Judge?.Reasoning,
                            Turns = r.Scores,
                        }),
                ],
            })
            .ToList();

        var judgeCost = EvalPricing.Estimate(EvalMetrics.EvaluatorModel, judgeUsage.Input, judgeUsage.CachedInput, judgeUsage.Output);

        var report = new EvalRunReport
        {
            RunId = runId,
            Label = label,
            StartedUtc = started,
            DurationSeconds = Math.Round(sw.Elapsed.TotalSeconds, 1),
            GitSha = sha,
            GitBranch = branch,
            GitDirty = dirty,
            SuiteVersion = suite.Version,
            Repeat = repeat,
            Model = host.Settings.OpenAiModel,
            AskReasoningEffort = host.Settings.AskReasoningEffort ?? "",
            CopilotReasoningEffort = host.Settings.CopilotReasoningEffort ?? "",
            ServiceTier = host.Settings.OpenAiServiceTier ?? "",
            ClassifierModel = host.Settings.ClassifierModel,
            JudgeModel = judge is null ? "off" : EvalMetrics.EvaluatorModel,
            McpEnabled = host.McpEnabled,
            ParityNotes = [.. host.ParityNotes],
            Spend = new EvalSpend
            {
                JudgeUsd = judge is null ? 0 : judgeCost,
                JudgeInputTokens = judgeUsage.Input,
                JudgeOutputTokens = judgeUsage.Output,
                Note = "Standard-tier list prices × measured tokens (cached input at the cached rate), incl. the topic classifier; semantic_search embedding calls are not metered (negligible).",
            },
            Cases = caseReports,
        }.Resummarise(); // one roll-up code path for fresh runs and re-read ones
        var summary = report.Summary;

        report.Save(Path.Combine(outDir, "results.json"));
        File.WriteAllText(Path.Combine(outDir, "summary.md"), EvalReportWriter.Markdown(report));
        WriteTranscripts(Path.Combine(outDir, "transcripts.jsonl"), results);

        Console.WriteLine();
        Console.WriteLine(EvalReportWriter.Markdown(report));
        Console.WriteLine($"[EVALS] results: {outDir}");

        // Cross-check of the production Copilot trace recorder (kept in memory by EvalHost):
        // the tool calls it logged should match what came over the wire.
        if (cases.Any(c => c.Surface == EvalSurface.Copilot))
        {
            await Task.Delay(250, ct); // traces are written fire-and-forget after each response
            var traced = host.CopilotTraces.Traces;
            var observed = results.Where(r => r.Case.Surface == EvalSurface.Copilot).SelectMany(r => r.Scores).Sum(s => s.ToolCalls);
            Console.WriteLine($"[EVALS] copilot traces: {traced.Count} request row(s), {traced.Sum(t => t.ServerToolCalls.Count)} server tool call(s) recorded vs {observed} observed over the wire");
        }

        // ── Compare with the baseline ────────────────────────────────────────────────────
        var baselinePath = Env("EVAL_BASELINE")?.ToLowerInvariant() == "off" ? "off" : PathEnv("EVAL_BASELINE") ?? Path.Combine(repoRoot, DefaultBaseline);
        EvalComparison.Result? comparison = null;
        if (!baselinePath.Equals("off", StringComparison.OrdinalIgnoreCase) && File.Exists(baselinePath))
        {
            var baseline = EvalRunReport.Load(baselinePath);
            // A filtered run is compared against the same subset of the baseline.
            if (cases.Count != suite.Cases.Count)
                baseline = Subset(baseline, [.. cases.Select(c => c.Id)]);
            comparison = EvalComparison.Compare(baseline, report);
            var md = EvalComparison.Markdown(baseline, report);
            File.WriteAllText(Path.Combine(outDir, "comparison.md"), md);
            Console.WriteLine(md);
        }

        Assert.IsLessThan(summary.Turns, summary.Errors, "every turn errored — the eval environment is broken (see transcripts.jsonl)");
        if (Env("EVAL_GATE") is not null)
        {
            Assert.IsNotNull(comparison, $"EVAL_GATE needs a baseline ({baselinePath} not found)");
            var worse = comparison.Metrics.Where(m => m.Verdict == EvalComparison.Worse && m.Metric.Target is not null).Select(m => m.Metric.Label).ToList();
            // One replicate flipping is noise; gate on clear case regressions only.
            var regressed = comparison.Regressions.Where(r => r.BaselinePass - r.CandidatePass >= EvalComparison.StrongCaseChange).Select(r => r.Id).ToList();
            Assert.IsEmpty(regressed, $"cases clearly regressed vs baseline: {string.Join(", ", regressed)}");
            Assert.IsEmpty(worse, $"success-criteria metrics worse than baseline: {string.Join(", ", worse)}");
        }
    }

    /// <summary>
    /// Diffs two finished runs without calling any model:
    /// <c>EVAL_COMPARE_BASELINE=a/results.json EVAL_COMPARE_CANDIDATE=b/results.json</c>.
    /// Writes <c>comparison.md</c> next to the candidate and prints it.
    /// </summary>
    [TestMethod]
    public void CompareRuns()
    {
        var baselinePath = PathEnv("EVAL_COMPARE_BASELINE");
        var candidatePath = PathEnv("EVAL_COMPARE_CANDIDATE");
        if (baselinePath is null || candidatePath is null)
        {
            Assert.Inconclusive("Set EVAL_COMPARE_BASELINE and EVAL_COMPARE_CANDIDATE to two results.json files.");
            return;
        }
        var md = EvalComparison.Markdown(EvalRunReport.Load(baselinePath), EvalRunReport.Load(candidatePath));
        var target = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(candidatePath))!, "comparison.md");
        File.WriteAllText(target, md);
        Console.WriteLine(md);
        Console.WriteLine($"[EVALS] comparison: {target}");
    }

    /// <summary>
    /// Rebuilds the roll-ups in <c>results.json</c> and <c>summary.md</c> from a finished run's
    /// per-turn scores, without calling any model:
    /// <c>EVAL_RESUMMARISE=eval-results/&lt;run&gt;/results.json</c>. With
    /// <c>EVAL_NOISE_REFERENCE=&lt;results.json of another run of the same code&gt;</c> it also
    /// records the measured A/A noise floor used by comparisons (do this when re-baselining).
    /// </summary>
    [TestMethod]
    public void ResummariseRun()
    {
        if (PathEnv("EVAL_RESUMMARISE") is not { } path)
        {
            Assert.Inconclusive("Set EVAL_RESUMMARISE to a results.json file.");
            return;
        }
        var report = EvalRunReport.Load(path).Resummarise();
        // Optional: a second run of the SAME code, to record the measured A/A noise floor.
        if (PathEnv("EVAL_NOISE_REFERENCE") is { } reference)
            report = report.WithNoiseFrom(EvalRunReport.Load(reference).Resummarise());
        report.Save(path);
        var md = EvalReportWriter.Markdown(report);
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, "summary.md"), md);
        Console.WriteLine(md);
    }

    // ── helpers ──────────────────────────────────────────────────────────────────────────

    static async Task<EvaluationResult> JudgeAsync(EvaluatorAgent judge, EvalCase c, List<TurnTrace> traces)
    {
        var multi = traces.Count > 1;
        var prompt = string.Join("\n", traces.Select((t, i) => multi ? $"(turn {i + 1}) {t.Prompt}" : t.Prompt));
        var calls = traces.SelectMany(t => t.ToolCalls).Select(k => new ConversationCapture.ToolCallRecord(k.Name, k.Arguments, k.Result)).ToList();
        var answer = string.Join("\n\n", traces.Select((t, i) => (multi ? $"(turn {i + 1}) " : "") + Cut(EvalScoring.VisibleOutput(t).Trim(), 1500)));
        var surface =
            c.Surface == EvalSurface.Copilot
                ? "SURFACE: the in-page Copilot sidebar. It has NO render_* tools — a concise prose answer is correct, and 'appropriate render tool' does not apply. "
                    + "Page-control tools (galaxy_map_*, knowledge_graph_*, timeline_*, sp4_*) run in the user's browser; calling them is the right way to act on the page. "
                : "SURFACE: the /ask page, which shows render_* tool output as the answer. ";
        var context =
            $"Active continuity filter: {c.Continuity}. "
            + (c.Page is { } p ? $"Page context: {p.Page}{(p.Subject is not null ? $", subject '{p.Subject}' (pageId {p.SubjectId})" : "")}. " : "")
            + (multi ? "This is a multi-turn conversation; judge every turn, including whether follow-ups resolved pronouns correctly. " : "");
        return await judge.EvaluateAsync(
            prompt,
            calls,
            answer,
            surface + context + (c.Rubric ?? "Answer the question correctly and efficiently from tool results."),
            testName: c.Id,
            maxResponseChars: 4000
        );
    }

    static List<EvalCase> Filter(List<EvalCase> cases, string? spec)
    {
        if (string.IsNullOrWhiteSpace(spec))
            return cases;
        var filters = spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return [.. cases.Where(c => filters.Any(f => Matches(c, f)))];

        static bool Matches(EvalCase c, string f)
        {
            if (f.StartsWith("tag:", StringComparison.OrdinalIgnoreCase))
                return c.Tags.Contains(f[4..], StringComparer.OrdinalIgnoreCase);
            if (f.StartsWith("category:", StringComparison.OrdinalIgnoreCase))
                return c.Category.Equals(f[9..], StringComparison.OrdinalIgnoreCase);
            if (f.StartsWith("surface:", StringComparison.OrdinalIgnoreCase))
                return c.Surface.ToString().Equals(f[8..], StringComparison.OrdinalIgnoreCase);
            return f.Contains('*') ? Regex.IsMatch(c.Id, "^" + Regex.Escape(f).Replace("\\*", ".*") + "$", RegexOptions.IgnoreCase) : c.Id.Contains(f, StringComparison.OrdinalIgnoreCase);
        }
    }

    static EvalRunReport Subset(EvalRunReport report, HashSet<string> ids)
    {
        var cases = report.Cases.Where(c => ids.Contains(c.Id)).ToList();
        var flat = cases.SelectMany(c => c.Runs.Select(r => (Case: c, Run: r))).ToList();
        return report with
        {
            Label = report.Label + " (subset)",
            Cases = cases,
            Summary = EvalSummary.From(flat),
            Replicates = report.Repeat > 1 ? [.. Enumerable.Range(1, report.Repeat).Select(r => EvalSummary.From(flat.Where(x => x.Run.Replicate == r)))] : [],
        };
    }

    static void WriteTranscripts(string path, IEnumerable<(EvalCase Case, int Replicate, List<TurnTrace> Traces, List<TurnScore> Scores, EvaluationResult? Judge)> results)
    {
        var json = new JsonSerializerOptions(EvalSuite.Json) { WriteIndented = false };
        using var w = new StreamWriter(path);
        foreach (var r in results.OrderBy(r => r.Case.Id).ThenBy(r => r.Replicate))
        {
            var turns = r.Traces.Select(t => t with { ToolCalls = [.. t.ToolCalls.Select(c => c with { Result = c.Result is null ? null : Cut(c.Result, 6000) })] });
            w.WriteLine(
                JsonSerializer.Serialize(
                    new
                    {
                        caseId = r.Case.Id,
                        replicate = r.Replicate,
                        turns,
                        judge = r.Judge,
                    },
                    json
                )
            );
        }
    }

    static (string? Sha, string? Branch, bool Dirty) GitInfo(string repoRoot)
    {
        var sha = Git(repoRoot, "rev-parse --short=10 HEAD");
        var branch = Git(repoRoot, "branch --show-current");
        // The run's own output is gitignored, so anything listed here is a real source change.
        var dirty = Git(repoRoot, "status --porcelain") is { Length: > 0 };
        return (sha, branch, dirty);
    }

    static string? Git(string cwd, string args)
    {
        try
        {
            using var p = Process.Start(
                new ProcessStartInfo("git", args)
                {
                    WorkingDirectory = cwd,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                }
            );
            var output = p!.StandardOutput.ReadToEnd().Trim();
            p.WaitForExit(5000);
            return p.ExitCode == 0 ? output : null;
        }
        catch
        {
            return null;
        }
    }

    static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (Directory.Exists(Path.Combine(dir.FullName, ".git")) || File.Exists(Path.Combine(dir.FullName, ".git")))
                return dir.FullName;
        return Directory.GetCurrentDirectory();
    }

    static string Slug(string s) => Regex.Replace(s.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');

    static string Cut(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    /// <summary>A path-valued knob. Relative paths are taken from the repo root (the test process runs from bin/).</summary>
    static string? PathEnv(string name) => Env(name) is { } p ? (Path.IsPathRooted(p) ? p : Path.GetFullPath(Path.Combine(RepoRoot(), p))) : null;

    static string? Env(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v.Trim() : null;
}
