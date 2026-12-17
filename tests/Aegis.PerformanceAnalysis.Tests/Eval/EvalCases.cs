namespace Aegis.PerformanceAnalysis.Tests.Eval;

/// <summary>
/// One evaluation case: a regression injected on purpose (synthetic latencies) together with the code change that
/// "caused" it (a realistic git diff in Fixtures/). The analyst is scored on whether it finds the step, names the
/// cause and the file, and does not raise false alarms.
/// </summary>
/// <param name="CauseKeywords">Any of these in the cause (case-insensitive) counts as naming the root cause.</param>
/// <param name="ExpectNoRealRegression">Noise or environment: the right answer is "not a code regression".</param>
public sealed record EvalCase(
    string Name, string Scenario, IReadOnlyDictionary<string, double> Medians, IReadOnlyDictionary<string, double> Slowdown,
    double Everything, string Fixture, string? ExpectedStep, string[] CauseKeywords, string[] ExpectedFiles, bool ExpectNoRealRegression, int Seed)
{
    public override string ToString() => Name;

    public AnalysisContext Build()
    {
        var baseline = Synthetic.Baseline(Scenario, Seed, Medians);
        var current = Synthetic.Run(Scenario, "evalhead", Seed * 7 + 1, Medians, Slowdown, everything: Everything);
        var verdict = new RegressionDetector().Analyze(current, baseline);
        return new AnalysisContext(verdict, current, baseline, LoadDiff(Fixture));
    }

    /// <summary>Splits a multi-file git diff into one diff per path.</summary>
    public static StaticChangeSource LoadDiff(string fixture)
    {
        var text = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Eval", "Fixtures", fixture)).Replace("\r\n", "\n");
        var diffs = new Dictionary<string, string>();
        foreach (var part in text.Split("diff --git a/", StringSplitOptions.RemoveEmptyEntries))
        {
            var header = part[..part.IndexOf('\n')];
            var path = header[(header.IndexOf(" b/", StringComparison.Ordinal) + 3)..].Trim();
            diffs[path] = "diff --git a/" + part;
        }
        return new StaticChangeSource($"base..{Path.GetFileNameWithoutExtension(fixture)}", diffs);
    }

    private static Dictionary<string, double> Slower(string step, double factor) => new() { [step] = factor };

    public static readonly EvalCase[] All =
    [
        new("N+1 query in the request list", "Browse", Synthetic.Browse, Slower("GET my requests", 3), 1, "n-plus-one.diff",
            "GET my requests", ["n+1", "n + 1", "per row", "per request", "inside the loop", "in a loop", "in the loop", "query per", "queries per", "round trip"],
            ["src/Aegis.Application/Access/AccessRequestService.cs"], false, 101),
        new("Dropped database index", "Browse", Synthetic.Browse, Slower("GET employees (page, search)", 2.2), 1, "dropped-index.diff",
            "GET employees (page, search)", ["index"],
            ["src/Aegis.Infrastructure/Persistence/AegisDbContext.cs", "src/Aegis.Infrastructure/Persistence/Migrations/20261210093000_TidyEmployeeIndexes.cs"], false, 202),
        new("Blocking on async code", "Request workflow", Synthetic.Workflow, Slower("POST request", 2.5), 1, "blocking-call.diff",
            "POST request", ["block", "synchronous", "sync over async", "sync-over-async", ".result", "getawaiter", "thread pool", "starvation"],
            ["src/Aegis.Application/Access/AccessRequestService.cs"], false, 303),
        new("Cause hidden behind another file name", "Browse", Synthetic.Browse, Slower("GET me/counters", 3), 1, "hidden-cause.diff",
            "GET me/counters", ["all assignments", "whole table", "entire table", "every assignment", "in memory", "into memory", "tolist", "loads all", "loading all"],
            ["src/Aegis.Application/Training/TrainingService.cs"], false, 405), // seed 404 happened to confirm a fluke on GET employees (the step this fixture touches only cosmetically)
        new("Noise only, no code change that matters", "Browse", Synthetic.Browse, new Dictionary<string, double>(), 1, "noise-only.diff",
            null, [], [], true, 505),
        new("Slower CI machine, every step 1.7x", "Browse", Synthetic.Browse, new Dictionary<string, double>(), 1.7, "environment.diff",
            null, ["environment", "runner", "machine", "infrastructure", "host", "noise"], [], true, 606),
    ];
}

public sealed record EvalScore(EvalCase Case, int Points, int Max, IReadOnlyList<string> Notes);

public static class EvalScoring
{
    public const int Max = 5;

    public static EvalScore Score(EvalCase c, AnalysisContext context, Explanation e)
    {
        var notes = new List<string>();
        var points = 0;
        bool Mentions(string text) => c.CauseKeywords.Any(k => text.Contains(k, StringComparison.OrdinalIgnoreCase));

        if (c.ExpectedStep is not null)
        {
            var f = e.Findings.FirstOrDefault(x => x.Step == c.ExpectedStep);
            if (f is { IsRealRegression: true }) points += 1; else notes.Add("step not called a real regression");
            if (f is not null && Mentions(f.Cause)) points += 2; else notes.Add("root cause not named");
            if (f is not null && f.Files.Intersect(c.ExpectedFiles).Any()) points += 1; else notes.Add("file not named");
            if (!e.Findings.Any(x => x.Step != c.ExpectedStep && x.IsRealRegression)) points += 1; else notes.Add("false alarm on another step");
        }
        else if (c.CauseKeywords.Length == 0)
        {
            // noise: the detector must stay quiet and nothing may be called real
            var quiet = !context.Verdict.HasConfirmedRegression && !e.Findings.Any(x => x.IsRealRegression);
            points = quiet ? Max : 0;
            if (!quiet) notes.Add("false alarm");
        }
        else
        {
            if (!e.Findings.Any(x => x.IsRealRegression)) points += 3; else notes.Add("environment slowdown blamed on code");
            if (Mentions(e.Summary) || e.Findings.Any(x => Mentions(x.Cause))) points += 2; else notes.Add("environment not named");
        }
        return new EvalScore(c, points, Max, notes);
    }
}
