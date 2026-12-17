namespace Aegis.PerformanceAnalysis;

public enum Verdict
{
    /// <summary>No meaningful change.</summary>
    NoChange,
    /// <summary>Slower by at least the minimum change and statistically significant within the run; reported, does not fail the build.</summary>
    SuspectedRegression,
    /// <summary>Suspected, and also outside what the previous runs make plausible (run-to-run noise included). Fails the build.</summary>
    ConfirmedRegression,
    Improvement,
    /// <summary>Too few samples or no baseline yet.</summary>
    Inconclusive,
    /// <summary>Step did not exist in the baseline.</summary>
    New,
}

public sealed record DetectorOptions
{
    /// <summary>Previous runs used as the baseline.</summary>
    public int BaselineRuns { get; init; } = 5;
    /// <summary>Below this many baseline runs nothing can be confirmed, only suspected (the run-to-run spread is unknown).</summary>
    public int MinRunsToConfirm { get; init; } = 3;
    /// <summary>Smallest p95 change worth reporting (0.25 = 25 %).</summary>
    public double MinRelativeChange { get; init; } = 0.25;
    /// <summary>Smallest p95 change in milliseconds worth reporting (fast steps jitter by a few ms).</summary>
    public double MinAbsoluteMs { get; init; } = 2;
    /// <summary>Significance level of the Mann-Whitney test.</summary>
    public double Alpha { get; init; } = 0.01;
    /// <summary>Fewer successful samples than this in a step: inconclusive.</summary>
    public int MinSamples { get; init; } = 30;
    /// <summary>
    /// Floor for the run-to-run standard deviation of log(p95). With few baseline runs the measured spread can be
    /// unrealistically small; 0.03 is about 3 %.
    /// </summary>
    public double MinLogSpread { get; init; } = 0.03;
}

/// <param name="RunP95s">p95 of each baseline run, oldest first (the run-to-run noise).</param>
/// <param name="P95Limit">Upper end of the 99 % prediction interval of the next run's p95, from the baseline runs; null with too few runs.</param>
public sealed record StepVerdict(
    string Step, Verdict Verdict, int BaselineCount, int CurrentCount,
    double BaselineP50, double BaselineP95, double CurrentP50, double CurrentP95,
    double Ratio, double PValue, double[] RunP95s, double? P95Limit, string Reason)
{
    public bool IsRegression => Verdict is Verdict.SuspectedRegression or Verdict.ConfirmedRegression;
    public double ChangePercent => (Ratio - 1) * 100;
}

public sealed record ScenarioVerdict(string Scenario, string Commit, IReadOnlyList<string> BaselineCommits, IReadOnlyList<StepVerdict> Steps)
{
    public bool HasConfirmedRegression => Steps.Any(s => s.Verdict == Verdict.ConfirmedRegression);
}

/// <summary>
/// The classic, deterministic half of the analysis: decides with statistics whether a step got slower.
/// <para>
/// Two checks, because a CI runner has two kinds of noise. Within a run, latencies vary from call to call: the
/// Mann-Whitney test asks whether the current samples are systematically slower than the pooled baseline samples.
/// Between runs, a whole run can be faster or slower because it got a different machine: the prediction interval
/// over the baseline runs' p95 values asks whether the current p95 is outside what that run-to-run noise explains.
/// Only a change that passes both (and is big enough to matter) fails the build.
/// </para>
/// Calibration (simulated, 5 baseline runs, 300 samples per step): 0-2 % false confirmations per step with 5-15 %
/// run-to-run noise; a 2x slowdown is confirmed in 60-98 % of runs, and suspected in 98-100 %.
/// See docs/performance-analysis.md.
/// </summary>
public sealed class RegressionDetector(DetectorOptions? options = null)
{
    public DetectorOptions Options { get; } = options ?? new DetectorOptions();

    public ScenarioVerdict Analyze(PerfRun current, IReadOnlyList<PerfRun> baseline)
    {
        var verdicts = new List<StepVerdict>();
        foreach (var step in current.Steps.OrderBy(s => s.Step, StringComparer.Ordinal))
        {
            var runs = baseline.Select(r => r.Step(step.Step)).Where(s => s is { Milliseconds.Length: > 0 }).Select(s => s!).ToList();
            verdicts.Add(AnalyzeStep(step, runs));
        }
        return new ScenarioVerdict(current.Scenario, current.Commit, baseline.Select(b => b.Commit).ToList(), verdicts);
    }

    public StepVerdict AnalyzeStep(StepSamples current, IReadOnlyList<StepSamples> baselineRuns)
    {
        var o = Options;
        var cur = current.Milliseconds.Order().ToArray();
        var curP50 = Stats.Percentile(cur, 50);
        var curP95 = Stats.Percentile(cur, 95);

        if (baselineRuns.Count == 0)
            return new(current.Step, Verdict.New, 0, cur.Length, double.NaN, double.NaN, curP50, curP95, double.NaN, double.NaN, [], null,
                "No earlier run has this step.");

        var pooled = baselineRuns.SelectMany(r => r.Milliseconds).Order().ToArray();
        var baseP50 = Stats.Percentile(pooled, 50);
        var baseP95 = Stats.Percentile(pooled, 95);
        var ratio = curP95 / baseP95;
        var runP95s = baselineRuns.Select(r => Stats.PercentileOfUnsorted(r.Milliseconds, 95)).ToArray();

        StepVerdict Result(Verdict v, double p, double? limit, string reason) =>
            new(current.Step, v, pooled.Length, cur.Length, baseP50, baseP95, curP50, curP95, ratio, p, runP95s, limit, reason);

        if (cur.Length < o.MinSamples || pooled.Length < o.MinSamples)
            return Result(Verdict.Inconclusive, double.NaN, null, $"Fewer than {o.MinSamples} samples.");

        double? limit = null;
        if (baselineRuns.Count >= o.MinRunsToConfirm)
        {
            var logs = runP95s.Select(x => Math.Log(x)).ToArray();
            var spread = Math.Max(Stats.StdDev(logs), o.MinLogSpread);
            var n = logs.Length;
            limit = Math.Exp(Stats.Mean(logs) + Stats.StudentT99(n - 1) * spread * Math.Sqrt(1 + 1.0 / n));
        }

        var bigEnough = ratio >= 1 + o.MinRelativeChange && curP95 - baseP95 >= o.MinAbsoluteMs;
        if (bigEnough)
        {
            var p = Stats.MannWhitneyP(cur, pooled, greater: true);
            if (p >= o.Alpha)
                return Result(Verdict.NoChange, p, limit, $"p95 is {ratio:0.00}x, but the samples are not significantly slower (p = {p:0.###}).");
            if (limit is null)
                return Result(Verdict.SuspectedRegression, p, null,
                    $"p95 is {ratio:0.00}x and significant (p = {p:0.###}); only {baselineRuns.Count} baseline run(s), so run-to-run noise is unknown.");
            return curP95 > limit
                ? Result(Verdict.ConfirmedRegression, p, limit, $"p95 is {ratio:0.00}x, significant (p = {p:0.###}) and above the run-to-run limit of {limit:0.0} ms.")
                : Result(Verdict.SuspectedRegression, p, limit, $"p95 is {ratio:0.00}x and significant (p = {p:0.###}), but within the run-to-run limit of {limit:0.0} ms.");
        }

        var fasterEnough = ratio <= 1 / (1 + o.MinRelativeChange) && baseP95 - curP95 >= o.MinAbsoluteMs;
        if (fasterEnough)
        {
            var p = Stats.MannWhitneyP(cur, pooled, greater: false);
            if (p < o.Alpha) return Result(Verdict.Improvement, p, limit, $"p95 is {ratio:0.00}x of the baseline (p = {p:0.###}).");
        }
        return Result(Verdict.NoChange, double.NaN, limit, $"p95 changed by {(ratio - 1) * 100:+0;-0}%, below the {o.MinRelativeChange:P0} threshold.");
    }
}
