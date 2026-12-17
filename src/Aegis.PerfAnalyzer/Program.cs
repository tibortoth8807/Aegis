using System.Text.Json;
using Aegis.Application.Common;
using Aegis.Infrastructure.Assistant;
using Aegis.PerformanceAnalysis;

// Usage:
//   dotnet run --project src/Aegis.PerfAnalyzer -- --results perf-results --history perf-history [--record]
//       [--repo .] [--fail-on confirmed|never] [--baseline-runs 5] [--out perf-analysis]
// Analyst: AEGIS_ANALYST_PROVIDER = rules (default) | ollama | openai,
//          AEGIS_ANALYST_ENDPOINT, AEGIS_ANALYST_MODEL, AEGIS_ANALYST_API_KEY
// Exit code 1 when a confirmed regression is found (unless --fail-on never), 2 on bad usage.

var options = Args.Parse(args);
if (options is null)
{
    Console.Error.WriteLine("usage: Aegis.PerfAnalyzer --results DIR --history DIR [--record] [--repo DIR] [--fail-on confirmed|never] [--baseline-runs N] [--out DIR]");
    return 2;
}

var current = PerfRunStore.LoadFolder(options.Results);
if (current.Count == 0)
{
    Console.Error.WriteLine($"No *.run.json files in {options.Results}.");
    return 2;
}

var store = new PerfRunStore(options.History);
var detector = new RegressionDetector(new DetectorOptions { BaselineRuns = options.BaselineRuns });
var model = AnalystModel.FromEnvironment();
IRegressionExplainer explainer = model is null ? new RuleBasedExplainer() : new LlmExplainer(model);
Console.WriteLine($"Analyst: {explainer.Name}");

var analyses = new List<ScenarioAnalysis>();
foreach (var run in current)
{
    var baseline = store.Baseline(run.Scenario, run.Environment, run.Commit, options.BaselineRuns);
    var verdict = detector.Analyze(run, baseline);
    IChangeSource changes = baseline.Count > 0 && options.Repo is not null && run.Commit != "local"
        ? new GitChangeSource(options.Repo, baseline[^1].Commit, run.Commit)
        : StaticChangeSource.None;
    Explanation explanation;
    try
    {
        explanation = await explainer.ExplainAsync(new AnalysisContext(verdict, run, baseline, changes), CancellationToken.None);
    }
    catch (InvalidOperationException e) // git missing or the base commit is not in the clone
    {
        explanation = await new RuleBasedExplainer().ExplainAsync(new AnalysisContext(verdict, run, baseline, StaticChangeSource.None), CancellationToken.None);
        explanation = explanation with { Warnings = [$"Code changes unavailable: {e.Message}", .. explanation.Warnings] };
    }
    analyses.Add(new ScenarioAnalysis(verdict, explanation));
}

var markdown = AnalysisReport.ToMarkdown(analyses);
Console.WriteLine(markdown);
Directory.CreateDirectory(options.Out);
await File.WriteAllTextAsync(Path.Combine(options.Out, "analysis.md"), markdown);
await File.WriteAllTextAsync(Path.Combine(options.Out, "analysis.json"),
    JsonSerializer.Serialize(analyses, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true, NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals }));
var summary = Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY");
if (!string.IsNullOrEmpty(summary)) await File.AppendAllTextAsync(summary, markdown + Environment.NewLine);

if (options.Record)
    foreach (var run in current)
        Console.WriteLine($"Recorded {store.Save(run)}");

var failed = options.FailOn == "confirmed" && analyses.Any(a => a.Verdict.HasConfirmedRegression);
return failed ? 1 : 0;

internal sealed record Args(string Results, string History, string? Repo, bool Record, string FailOn, int BaselineRuns, string Out)
{
    public static Args? Parse(string[] a)
    {
        string? results = null, history = null, repo = null, failOn = "confirmed", output = "perf-analysis";
        var record = false;
        var baselineRuns = 5;
        for (var i = 0; i < a.Length; i++)
        {
            string Next() => i + 1 < a.Length ? a[++i] : throw new ArgumentException($"{a[i]} needs a value");
            switch (a[i])
            {
                case "--results": results = Next(); break;
                case "--history": history = Next(); break;
                case "--repo": repo = Next(); break;
                case "--record": record = true; break;
                case "--fail-on": failOn = Next(); break;
                case "--baseline-runs": baselineRuns = int.Parse(Next(), System.Globalization.CultureInfo.InvariantCulture); break;
                case "--out": output = Next(); break;
                default: return null;
            }
        }
        return results is null || history is null || failOn is not ("confirmed" or "never") || baselineRuns < 1
            ? null
            : new Args(results, history, repo, record, failOn, baselineRuns, output);
    }
}

/// <summary>Builds the analyst's language model from environment variables; null means the rule-based analyst.</summary>
public static class AnalystModel
{
    public static IChatModel? FromEnvironment(string prefix = "AEGIS_ANALYST_")
    {
        var provider = (Environment.GetEnvironmentVariable(prefix + "PROVIDER") ?? "rules").ToLowerInvariant();
        if (provider is "rules" or "builtin" or "") return null;
        var o = new AssistantOptions
        {
            Provider = provider,
            Endpoint = Environment.GetEnvironmentVariable(prefix + "ENDPOINT") ?? (provider == "openai" ? "https://api.openai.com" : "http://localhost:11434"),
            Model = Environment.GetEnvironmentVariable(prefix + "MODEL") ?? (provider == "openai" ? "gpt-4o-mini" : "llama3.2"),
            ApiKey = Environment.GetEnvironmentVariable(prefix + "API_KEY"),
            TimeoutSeconds = int.TryParse(Environment.GetEnvironmentVariable(prefix + "TIMEOUT"), out var t) ? t : 300,
        };
        var http = new HttpClient { BaseAddress = new Uri(o.Endpoint), Timeout = TimeSpan.FromSeconds(o.TimeoutSeconds) };
        return provider switch
        {
            "ollama" => new OllamaChatModel(http, o),
            "openai" => new OpenAiChatModel(http, o),
            _ => throw new ArgumentException($"Unknown {prefix}PROVIDER '{provider}' (rules, ollama, openai)."),
        };
    }
}
