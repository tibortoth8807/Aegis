using System.Globalization;

namespace Aegis.PerformanceAnalysis;

/// <summary>Everything an analyst may look at for one scenario.</summary>
public sealed record AnalysisContext(ScenarioVerdict Verdict, PerfRun Current, IReadOnlyList<PerfRun> Baseline, IChangeSource Changes);

/// <param name="IsRealRegression">The analyst's opinion; the build gate never uses it.</param>
/// <param name="Confidence">high, medium or low.</param>
public sealed record Finding(string Step, bool IsRealRegression, string Cause, IReadOnlyList<string> Files, string Confidence);

/// <param name="Source">Which analyst wrote it, e.g. "rules" or "ollama:llama3.2".</param>
/// <param name="Warnings">What the guardrails corrected or the analyst could not do.</param>
public sealed record Explanation(string Source, string Summary, IReadOnlyList<Finding> Findings, IReadOnlyList<string> Warnings, int ToolCalls = 0);

/// <summary>Explains a verdict in words. Never decides pass or fail: that is the detector's job.</summary>
public interface IRegressionExplainer
{
    string Name { get; }
    Task<Explanation> ExplainAsync(AnalysisContext context, CancellationToken ct);
}

/// <summary>
/// The classic analyst, used when no language model is configured and as the fallback when the model fails.
/// It can say which changed files match a slow endpoint by name and spot a slowdown that hits every step alike
/// (a slower machine rather than slower code), but it cannot read code.
/// </summary>
public sealed class RuleBasedExplainer : IRegressionExplainer
{
    public string Name => "rules";

    public async Task<Explanation> ExplainAsync(AnalysisContext context, CancellationToken ct)
    {
        var steps = context.Verdict.Steps;
        var regressed = steps.Where(s => s.IsRegression).ToList();
        if (regressed.Count == 0)
            return new(Name, "No step got significantly slower.", [], []);

        var files = await context.Changes.ChangedFilesAsync(ct);
        var code = files.Where(f => IsCode(f.Path)).ToList();
        var comparable = steps.Where(s => s.Verdict is not (Verdict.New or Verdict.Inconclusive)).ToList();
        var uniform = comparable.Count >= 3 && regressed.Count >= Math.Ceiling(0.7 * comparable.Count)
                      && regressed.Max(s => s.Ratio) / regressed.Min(s => s.Ratio) < 1.5;

        var findings = new List<Finding>();
        foreach (var s in regressed)
        {
            var matches = code.Select(f => (f.Path, Score: Score(s.Step, f.Path))).Where(x => x.Score > 0)
                .OrderByDescending(x => x.Score).ThenBy(x => x.Path, StringComparer.Ordinal).Take(3).Select(x => x.Path).ToList();
            var numbers = string.Create(CultureInfo.InvariantCulture, $"p95 {s.BaselineP95:0.0} → {s.CurrentP95:0.0} ms ({s.Ratio:0.00}x)");
            string cause;
            if (uniform)
                cause = $"{numbers}. Every step slowed down by a similar factor: more likely a slower environment (CI runner, database host) than a code change.";
            else if (code.Count == 0)
                cause = $"{numbers}. No code changed since the baseline: environment, data volume or a dependency.";
            else if (matches.Count > 0)
                cause = $"{numbers}. {matches.Count} changed file(s) match this endpoint by name (listed). Configure a language model for a root-cause explanation.";
            else
                cause = $"{numbers}. None of the {code.Count} changed code files matches this endpoint by name.";
            if (s.Verdict == Verdict.SuspectedRegression && !uniform)
                cause += " Only suspected: the change is within what earlier runs make plausible, so it may be noise.";
            // the rules call only confirmed regressions real; suspected ones are left to a human (or the AI analyst)
            findings.Add(new(s.Step, !uniform && s.Verdict == Verdict.ConfirmedRegression, cause, uniform ? new List<string>() : matches, "low"));
        }

        var summary = uniform
            ? $"{regressed.Count} of {comparable.Count} steps slowed down by a similar factor: probably the environment, not the code."
            : $"{regressed.Count} step(s) slower: {string.Join(", ", regressed.Select(r => r.Step))}.";
        return new(Name, summary, findings, []);
    }

    internal static bool IsCode(string path) =>
        path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".sql", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".ts", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".tsx", StringComparison.OrdinalIgnoreCase)
        || (path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && !path.Contains("package", StringComparison.OrdinalIgnoreCase));

    /// <summary>How many words of the step name ("GET my requests") appear in the file path (AccessRequestService.cs).</summary>
    internal static int Score(string step, string path)
    {
        var p = path.ToLowerInvariant();
        var words = step.ToLowerInvariant()
            .Split([' ', '/', '(', ')', ',', '-', '_'], StringSplitOptions.RemoveEmptyEntries)
            .Where(w => w.Length > 3 && w is not ("page" or "search" or "detail" or "post" or "mine"))
            .Select(w => w.EndsWith('s') ? w[..^1] : w)
            .Distinct();
        return words.Count(p.Contains);
    }
}
