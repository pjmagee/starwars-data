using StarWarsData.Tests.Infrastructure.Evals;

namespace StarWarsData.Tests.Unit;

/// <summary>Roll-up, report and baseline-vs-candidate comparison for the spec 046 eval suite.</summary>
[TestClass]
[TestCategory(TestTiers.Unit)]
public class EvalReportTests
{
    static TurnScore Turn(int turn = 1, bool pass = true, int calls = 2, int empty = 0, bool? firstHit = null, bool? renderOk = null, long ms = 1000, string? failure = null) =>
        new()
        {
            Turn = turn,
            Pass = pass,
            Failures = failure is null ? (pass ? [] : ["failed"]) : [failure],
            ToolCalls = calls,
            ToolSequence = [.. Enumerable.Repeat("search_entities", calls)],
            FirstToolFamily = calls > 0 ? "kg" : "none",
            EmptyResults = empty,
            Entities = firstHit is null ? [] : [new EntityScore("X", true, firstHit.Value ? 1 : 2, firstHit, firstHit)],
            RenderExpect = renderOk is null ? null : "required",
            RenderOk = renderOk,
            InputTokens = 50_000,
            FirstCallInputTokens = 24_000,
            ModelCalls = 2,
            Ms = ms,
            CostUsd = 0.001,
        };

    static CaseReport Case(string id, string category, params CaseRunReport[] runs) =>
        new()
        {
            Id = id,
            Category = category,
            Runs = [.. runs],
        };

    static CaseRunReport Run(int replicate, int? judge, params TurnScore[] turns) =>
        new()
        {
            Replicate = replicate,
            Pass = turns.All(t => t.Pass),
            JudgeScore = judge,
            JudgePass = judge >= 4,
            Turns = [.. turns],
        };

    static EvalRunReport Report(string label, params CaseReport[] cases)
    {
        var flat = cases.SelectMany(c => c.Runs.Select(r => (Case: c, Run: r))).ToList();
        var repeat = cases.Max(c => c.Runs.Count);
        return new EvalRunReport
        {
            RunId = label,
            Label = label,
            SuiteVersion = "1.0.0",
            Model = "gpt-6-luna",
            Repeat = repeat,
            Summary = EvalSummary.From(flat),
            BySurface = new() { ["ask"] = EvalSummary.From(flat) },
            ByCategory = flat.GroupBy(x => x.Case.Category).ToDictionary(g => g.Key, g => EvalSummary.From(g)),
            Replicates = repeat > 1 ? [.. Enumerable.Range(1, repeat).Select(r => EvalSummary.From(flat.Where(x => x.Run.Replicate == r)))] : [],
            Cases = [.. cases],
        };
    }

    [TestMethod]
    public void Summary_RollsUpTheSuccessCriteria()
    {
        var report = Report(
            "base",
            Case("a", "entity-lookup", Run(1, 5, Turn(calls: 1, firstHit: true, renderOk: true), Turn(turn: 2, calls: 3, empty: 1))),
            Case("b", "entity-lookup", Run(1, 3, Turn(pass: false, calls: 9, firstHit: false, renderOk: false))),
            Case("c", "chart", Run(1, null, Turn(calls: 2, renderOk: true)))
        );
        var s = report.Summary;

        Assert.AreEqual(3, s.Cases);
        Assert.AreEqual(4, s.Turns);
        Assert.AreEqual(2d / 3, s.PassRate, 1e-9);
        Assert.AreEqual(2, s.MedianToolCalls); // calls sorted: 1,2,3,9 → nearest-rank median = 2
        Assert.AreEqual(9, s.P90ToolCalls);
        Assert.AreEqual(0.25, s.EmptyResultTurnRate, 1e-9);
        Assert.AreEqual(0.5, s.FirstLookupCorrectRate!.Value, 1e-9);
        Assert.AreEqual(2d / 3, s.RenderWhenExpectedRate!.Value, 1e-9);
        Assert.AreEqual(1, s.FollowUpTurns);
        Assert.AreEqual(1d, s.FollowUpPassRate);
        Assert.AreEqual(4d, s.JudgeMean);
        Assert.AreEqual(2, s.Judged);
        Assert.AreEqual(24_000, s.MedianFirstCallInputTokens);
        Assert.AreEqual(0.004, s.CostUsd!.Value, 1e-9);
        Assert.AreEqual(2, report.ByCategory["entity-lookup"].Cases);
    }

    [TestMethod]
    public void Resummarise_RebuildsRollUps_AndSkippedTurnsDoNotHideTheSpend()
    {
        var notRun = new TurnScore
        {
            Turn = 2,
            Pass = false,
            Error = EvalRunReport.NotRun,
            Failures = ["not run: an earlier turn errored"],
        };
        var original = Report("base", Case("a", "c", Run(1, null, Turn(pass: false, failure: "error: timeout after 300s"), notRun)), Case("b", "c", Run(1, 5, Turn())));
        var stale = original with
        {
            Summary = new EvalSummary(),
            BySurface = [],
            ByCategory = [],
            Spend = new EvalSpend { JudgeUsd = 0.5 },
        };

        var rebuilt = stale.Resummarise();

        Assert.AreEqual(original.Summary, rebuilt.Summary);
        Assert.AreEqual(3, rebuilt.Summary.Turns);
        Assert.AreEqual(0.002, rebuilt.Summary.CostUsd!.Value, 1e-9, "the skipped turn has no cost of its own but must not null the total");
        Assert.AreEqual(0.502, rebuilt.Spend.TotalUsd!.Value, 1e-9);
        Assert.AreEqual(2, rebuilt.ByCategory["c"].Cases);
        Assert.AreEqual(2, rebuilt.BySurface["ask"].Cases);
    }

    [TestMethod]
    public void Summary_OfNothing_IsEmptyNotAnException() => Assert.AreEqual(0, EvalSummary.From([]).Turns);

    [TestMethod]
    [DataRow(new double[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 }, 0.5, 5)]
    [DataRow(new double[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 }, 0.9, 9)]
    [DataRow(new double[] { 7 }, 0.9, 7)]
    public void Percentile_IsNearestRank(double[] sorted, double p, double expected) => Assert.AreEqual(expected, EvalSummary.Percentile(sorted, p));

    [TestMethod]
    public void Compare_ReportsBetterWorseRegressionsAndFixes()
    {
        var baseline = Report(
            "baseline",
            Case("stays", "c", Run(1, 4, Turn(calls: 6, firstHit: false))),
            Case("fixed", "c", Run(1, 2, Turn(pass: false, calls: 9, empty: 1))),
            Case("regressed", "c", Run(1, 5, Turn(calls: 2))),
            Case("dropped", "c", Run(1, 5, Turn()))
        );
        var candidate = Report(
            "candidate",
            Case("stays", "c", Run(1, 5, Turn(calls: 2, firstHit: true))),
            Case("fixed", "c", Run(1, 5, Turn(calls: 2))),
            Case("regressed", "c", Run(1, 2, Turn(pass: false, calls: 2, failure: "no render (expected any render_*)"))),
            Case("added", "c", Run(1, 5, Turn()))
        );

        var result = EvalComparison.Compare(baseline, candidate);

        CollectionAssert.AreEqual(new[] { "regressed" }, result.Regressions.Select(r => r.Id).ToArray());
        CollectionAssert.AreEqual(new[] { "turn 1: no render (expected any render_*)" }, result.Regressions[0].NewFailures);
        CollectionAssert.AreEqual(new[] { "fixed" }, result.Fixes.Select(r => r.Id).ToArray());
        CollectionAssert.AreEqual(new[] { "dropped" }, result.OnlyInBaseline);
        CollectionAssert.AreEqual(new[] { "added" }, result.OnlyInCandidate);
        CollectionAssert.AreEquivalent(new[] { "stays", "fixed" }, result.CallChanges.Select(c => c.Id).ToArray());

        string Verdict(string key) => result.Metrics.Single(m => m.Metric.Key == key).Verdict;
        Assert.AreEqual(EvalComparison.Better, Verdict("p90ToolCalls"));
        Assert.AreEqual(EvalComparison.Better, Verdict("firstLookupCorrectRate"));
        Assert.AreEqual(EvalComparison.Better, Verdict("emptyResultTurnRate"));
        Assert.AreEqual(EvalComparison.Same, Verdict("passRate"));

        var md = EvalComparison.Markdown(baseline, candidate);
        Assert.Contains("Cases: 1 clearly fixed, 1 clearly regressed", md);
        Assert.Contains("`regressed`: 100 % → 0 %", md.Replace(" ", " "));
        Assert.Contains("single replicate", md);
    }

    [TestMethod]
    public void Compare_ChangeInsideTheBaselinesOwnReplicateSpread_IsNoise()
    {
        // Same code, three replicates: p90 calls ranged 4..8 between replicates.
        var baseline = Report("baseline", Case("a", "c", Run(1, 4, Turn(calls: 4)), Run(2, 4, Turn(calls: 8)), Run(3, 4, Turn(calls: 6))));
        var slightlyWorse = Report("candidate", Case("a", "c", Run(1, 4, Turn(calls: 9))));
        var muchWorse = Report("candidate", Case("a", "c", Run(1, 4, Turn(calls: 14))));

        string P90(EvalRunReport candidate) => EvalComparison.Compare(baseline, candidate).Metrics.Single(m => m.Metric.Key == "p90ToolCalls").Verdict;
        Assert.AreEqual(EvalComparison.Noise, P90(slightlyWorse)); // 8 → 9, spread is 4
        Assert.AreEqual(EvalComparison.Worse, P90(muchWorse)); // 8 → 14
    }

    [TestMethod]
    public void Compare_MeasuredAANoiseFloor_WidensTheBand_AndOneFlippedReplicateIsNotAClearRegression()
    {
        // Two runs of the same code: judge mean 4.33 vs 3.67, though each run's replicates agree.
        var runA = Report("a", Case("x", "c", Run(1, 5, Turn()), Run(2, 4, Turn()), Run(3, 4, Turn())));
        var runB = Report("b", Case("x", "c", Run(1, 4, Turn()), Run(2, 4, Turn()), Run(3, 3, Turn())));
        var baseline = runA.WithNoiseFrom(runB);
        Assert.AreEqual(0.666667, baseline.NoiseFloor["judgeMean"], 1e-6);

        var candidate = Report("candidate", Case("x", "c", Run(1, 4, Turn()), Run(2, 4, Turn()), Run(3, 4, Turn(pass: false))));
        var result = EvalComparison.Compare(baseline, candidate);

        Assert.AreEqual(EvalComparison.Noise, result.Metrics.Single(m => m.Metric.Key == "judgeMean").Verdict, "4.33 → 4.00 is inside the measured A/A wobble");
        Assert.AreEqual(EvalComparison.Worse, EvalComparison.Compare(runA, candidate).Metrics.Single(m => m.Metric.Key == "passRate").Verdict, "without a floor a 100 % → 67 % drop counts");
        var regression = result.Regressions.Single();
        Assert.IsLessThan(EvalComparison.StrongCaseChange, regression.BaselinePass!.Value - regression.CandidatePass!.Value, "one of three replicates failing is not a clear regression");
        Assert.Contains("0 clearly regressed", EvalComparison.Markdown(baseline, candidate));
    }

    [TestMethod]
    public void Report_RoundTripsThroughJson_AndRendersMarkdown()
    {
        var report = Report("base", Case("a", "entity-lookup", Run(1, 5, Turn(firstHit: true, renderOk: true)))) with
        {
            ParityNotes = ["database=starwars-dev"],
            McpEnabled = true,
            Spend = new EvalSpend
            {
                AgentUsd = 0.01,
                JudgeUsd = 0.02,
                TotalUsd = 0.03,
            },
        };
        var path = Path.Combine(Path.GetTempPath(), $"eval-report-{Guid.NewGuid():N}.json");
        try
        {
            report.Save(path);
            var loaded = EvalRunReport.Load(path);
            Assert.AreEqual(report.Summary, loaded.Summary);
            Assert.AreEqual("a", loaded.Cases.Single().Id);
            Assert.IsTrue(loaded.Cases[0].Runs[0].Turns[0].Entities[0].FirstLookupHit);
        }
        finally
        {
            File.Delete(path);
        }

        var md = EvalReportWriter.Markdown(report);
        Assert.Contains("## Success criteria", md);
        Assert.Contains("| Correct entity on first lookup | ≥ 95% |", md);
        Assert.Contains("`a` | 1/1 |", md);
        Assert.Contains("$0.030", md);
        Assert.Contains("- database=starwars-dev", md);
    }
}
