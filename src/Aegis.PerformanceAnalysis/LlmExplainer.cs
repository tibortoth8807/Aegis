using System.Globalization;
using System.Text;
using System.Text.Json;
using Aegis.Application.Common;

namespace Aegis.PerformanceAnalysis;

/// <summary>
/// The AI analyst: a language model that reads the detector's numbers, asks for more data through tools
/// (changed files, diffs, history, distributions) and explains which step slowed down and why.
/// <list type="bullet">
/// <item>The model never computes numbers: every figure it sees was computed here, and it is told to quote only those.</item>
/// <item>The model never decides pass or fail: the detector does. The explanation is advisory.</item>
/// <item>Its answer is checked (guardrails): unknown steps and files are dropped, disagreements with the statistics are
/// flagged, unexplained regressions are listed. If the model fails or answers garbage, the rule-based analyst answers.</item>
/// </list>
/// Tools are called with a small JSON protocol in plain text, so any chat model works (Ollama, OpenAI-compatible),
/// not only those with native function calling.
/// </summary>
public sealed class LlmExplainer(IChatModel model, IRegressionExplainer? fallback = null, int maxToolCalls = 6) : IRegressionExplainer
{
    private readonly IRegressionExplainer _fallback = fallback ?? new RuleBasedExplainer();

    public string Name => model.Name;

    internal const string SystemPrompt = """
        You are a senior performance engineer reviewing the load-test results of a .NET web API (ASP.NET Core, EF Core).
        A statistical detector has already decided which steps (API calls) got slower. Its verdicts and numbers are
        correct: do not recompute or contradict the numbers, and quote only numbers that appear in the data you are given.
        Your job is to explain WHY: find the most likely cause in the code changes, or say that the slowdown looks like
        environment noise (for example every endpoint slower by the same factor with no relevant code change).

        Answer with exactly one JSON object and nothing else. Either call a tool:
          {"tool": "changed_files"}
          {"tool": "diff", "path": "<a path from changed_files>"}
          {"tool": "history", "step": "<step name>"}
          {"tool": "distribution", "step": "<step name>"}
        or give the final answer:
          {"final": {"summary": "<two or three sentences>",
                     "findings": [{"step": "<step name>", "real": true, "cause": "<one or two sentences, name the code construct>",
                                   "files": ["<path>"], "confidence": "high|medium|low"}]}}
        Give one finding for every step the detector marked as a regression. "real" is false when you believe the
        slowdown is noise or environment. Typical causes: a database query inside a loop (N+1), a missing or dropped
        index, blocking on async code (.Result, .Wait(), Thread.Sleep), loading whole tables into memory, extra
        serialization, lock contention, a new external call. Read the diffs before blaming a file.
        """;

    public async Task<Explanation> ExplainAsync(AnalysisContext context, CancellationToken ct)
    {
        var regressed = context.Verdict.Steps.Where(s => s.IsRegression).ToList();
        if (regressed.Count == 0)
            return new(Name, "No step got significantly slower; nothing to explain.", [], []);

        var conversation = new List<ChatTurn> { new("user", await BriefingAsync(context, ct)) };
        var warnings = new List<string>();
        var toolCalls = 0;
        var badAnswers = 0;
        try
        {
            while (true)
            {
                var answer = await model.CompleteAsync(SystemPrompt, conversation, ct);
                conversation.Add(new("assistant", answer));
                using var json = TryParse(answer);
                if (json is null)
                {
                    if (++badAnswers > 1) throw new InvalidDataException("the model did not answer with JSON twice");
                    conversation.Add(new("user", "That was not a single JSON object. Answer again with exactly one JSON object as described."));
                    continue;
                }
                var root = json.RootElement;
                if (root.TryGetProperty("final", out var final))
                    return await CheckAsync(context, Parse(final), toolCalls, warnings, ct);

                if (!root.TryGetProperty("tool", out var toolName) || toolName.ValueKind != JsonValueKind.String)
                {
                    if (++badAnswers > 1) throw new InvalidDataException("the model sent neither a tool call nor a final answer twice");
                    conversation.Add(new("user", "Expected {\"tool\": ...} or {\"final\": ...}."));
                    continue;
                }
                if (++toolCalls > maxToolCalls)
                {
                    conversation.Add(new("user", $"Tool budget of {maxToolCalls} calls used up. Give the final answer now."));
                    continue;
                }
                var result = await RunToolAsync(context, toolName.GetString()!, root, ct);
                conversation.Add(new("user", $"Tool result ({toolName.GetString()}):\n{result}"));
            }
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            var rules = await _fallback.ExplainAsync(context, ct);
            return rules with
            {
                Source = $"{rules.Source} (fallback)",
                Warnings = [$"The language model {Name} failed ({e.Message}); the rule-based analysis is shown instead.", .. rules.Warnings],
                ToolCalls = toolCalls,
            };
        }
    }

    /// <summary>The first message: the detector's verdicts as a table, plus the scope of the changes.</summary>
    internal static async Task<string> BriefingAsync(AnalysisContext c, CancellationToken ct)
    {
        var inv = CultureInfo.InvariantCulture;
        var files = await c.Changes.ChangedFilesAsync(ct);
        var sb = new StringBuilder();
        sb.AppendLine(inv, $"Scenario: {c.Verdict.Scenario}");
        sb.AppendLine(inv, $"Measured commit: {c.Verdict.Commit}; baseline: {c.Baseline.Count} earlier run(s) ({string.Join(", ", c.Verdict.BaselineCommits.Select(Short))})");
        sb.AppendLine(inv, $"Code changes {c.Changes.Range}: {files.Count} file(s) changed. Use the changed_files tool to list them.");
        sb.AppendLine();
        sb.AppendLine("Detector verdicts (latencies in ms; p95 over successful calls):");
        sb.AppendLine("step | verdict | baseline p50 | baseline p95 | current p50 | current p95 | ratio p95 | p-value");
        foreach (var s in c.Verdict.Steps)
            sb.AppendLine(inv, $"{s.Step} | {s.Verdict} | {s.BaselineP50:0.0} | {s.BaselineP95:0.0} | {s.CurrentP50:0.0} | {s.CurrentP95:0.0} | {s.Ratio:0.00} | {s.PValue:0.####}");
        sb.AppendLine();
        sb.Append("Explain the steps marked SuspectedRegression or ConfirmedRegression.");
        return sb.ToString();
    }

    internal static async Task<string> RunToolAsync(AnalysisContext c, string tool, JsonElement call, CancellationToken ct)
    {
        var inv = CultureInfo.InvariantCulture;
        string Arg(string name) => call.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
        switch (tool)
        {
            case "changed_files":
            {
                var files = await c.Changes.ChangedFilesAsync(ct);
                return files.Count == 0 ? "No files changed." : string.Join('\n', files.Select(f => $"{f.Path} (+{f.Added} -{f.Removed})"));
            }
            case "diff":
            {
                var path = Arg("path");
                var files = await c.Changes.ChangedFilesAsync(ct);
                if (!files.Any(f => f.Path == path)) return $"'{path}' is not in the list of changed files.";
                return await c.Changes.DiffAsync(path, ct);
            }
            case "history":
            {
                var step = Arg("step");
                var lines = c.Baseline.Append(c.Current).Select(r => (r, s: r.Step(step))).Where(x => x.s is not null)
                    .Select(x => string.Create(inv, $"{Short(x.r.Commit)} {x.r.RecordedAt:yyyy-MM-dd HH:mm}: p50 {Stats.PercentileOfUnsorted(x.s!.Milliseconds, 50):0.0}, p95 {Stats.PercentileOfUnsorted(x.s.Milliseconds, 95):0.0}, n {x.s.Milliseconds.Length}, errors {x.s.Errors}{(x.r == c.Current ? " (current)" : "")}"))
                    .ToList();
                return lines.Count == 0 ? $"Unknown step '{step}'." : string.Join('\n', lines);
            }
            case "distribution":
            {
                var step = Arg("step");
                var current = c.Current.Step(step);
                if (current is null) return $"Unknown step '{step}'.";
                var baseline = c.Baseline.Select(r => r.Step(step)).Where(s => s is not null).SelectMany(s => s!.Milliseconds).ToArray();
                return $"baseline: {Describe(baseline)}\ncurrent:  {Describe(current.Milliseconds)}";
            }
            default:
                return $"Unknown tool '{tool}'. Tools: changed_files, diff, history, distribution.";
        }
    }

    /// <summary>Percentiles and a coarse histogram, so the model can tell "everything shifted" from "a slow tail appeared".</summary>
    internal static string Describe(double[] values)
    {
        if (values.Length == 0) return "no samples";
        var s = values.Order().ToArray();
        var inv = CultureInfo.InvariantCulture;
        double[] edges = [1, 2, 5, 10, 20, 50, 100, 200, 500, 1000];
        var counts = new int[edges.Length + 1];
        foreach (var v in s)
        {
            var i = Array.FindIndex(edges, e => v < e);
            counts[i < 0 ? edges.Length : i]++;
        }
        var buckets = new List<string>();
        for (var i = 0; i < counts.Length; i++)
        {
            if (counts[i] == 0) continue;
            var label = i == 0 ? $"<{edges[0]}" : i == edges.Length ? $">={edges[^1]}" : $"{edges[i - 1]}-{edges[i]}";
            buckets.Add(string.Create(inv, $"{label} ms: {100.0 * counts[i] / s.Length:0}%"));
        }
        return string.Create(inv, $"n {s.Length}, min {s[0]:0.0}, p50 {Stats.Percentile(s, 50):0.0}, p90 {Stats.Percentile(s, 90):0.0}, p95 {Stats.Percentile(s, 95):0.0}, p99 {Stats.Percentile(s, 99):0.0}, max {s[^1]:0.0}; ")
               + string.Join(", ", buckets);
    }

    /// <summary>Finds the JSON object in an answer (models like to wrap it in ```json fences or add a sentence).</summary>
    internal static JsonDocument? TryParse(string answer)
    {
        var start = answer.IndexOf('{');
        var end = answer.LastIndexOf('}');
        if (start < 0 || end <= start) return null;
        try
        {
            var doc = JsonDocument.Parse(answer.AsMemory(start, end - start + 1));
            if (doc.RootElement.ValueKind == JsonValueKind.Object) return doc;
            doc.Dispose();
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed record RawAnswer(string Summary, List<Finding> Findings);

    private static RawAnswer Parse(JsonElement final)
    {
        string Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : "";
        var findings = new List<Finding>();
        if (final.TryGetProperty("findings", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var f in list.EnumerateArray())
            {
                if (f.ValueKind != JsonValueKind.Object) continue;
                var real = !f.TryGetProperty("real", out var r) || r.ValueKind != JsonValueKind.False;
                var files = f.TryGetProperty("files", out var fs) && fs.ValueKind == JsonValueKind.Array
                    ? fs.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList()
                    : new List<string>();
                var confidence = Str(f, "confidence").ToLowerInvariant();
                findings.Add(new(Str(f, "step"), real, Str(f, "cause"), files, confidence is "high" or "medium" or "low" ? confidence : "low"));
            }
        }
        return new(Str(final, "summary"), findings);
    }

    /// <summary>Guardrails: the model's answer is checked against the detector and the real list of changed files.</summary>
    private async Task<Explanation> CheckAsync(AnalysisContext c, RawAnswer raw, int toolCalls, List<string> warnings, CancellationToken ct)
    {
        var steps = c.Verdict.Steps.ToDictionary(s => s.Step, StringComparer.Ordinal);
        var changed = (await c.Changes.ChangedFilesAsync(ct)).Select(f => f.Path).ToHashSet(StringComparer.Ordinal);
        var kept = new List<Finding>();
        foreach (var f in raw.Findings)
        {
            if (!steps.TryGetValue(f.Step, out var verdict))
            {
                warnings.Add($"Dropped a finding for '{f.Step}', which is not a step of this scenario.");
                continue;
            }
            if (kept.Any(k => k.Step == f.Step)) continue;
            var unknown = f.Files.Where(p => !changed.Contains(p)).ToList();
            if (unknown.Count > 0) warnings.Add($"Ignored files that did not change: {string.Join(", ", unknown)}.");
            if (f.IsRealRegression && !verdict.IsRegression)
                warnings.Add($"The model calls '{f.Step}' a regression, but the statistics do not ({verdict.Verdict}).");
            kept.Add(f with { Files = f.Files.Where(changed.Contains).ToList() });
        }
        foreach (var s in c.Verdict.Steps.Where(s => s.IsRegression && kept.All(k => k.Step != s.Step)))
            warnings.Add($"The model did not explain '{s.Step}' ({s.Verdict}).");
        var summary = raw.Summary.Length > 0 ? raw.Summary : "(the model gave no summary)";
        return new(Name, summary, kept, warnings, toolCalls);
    }

    private static string Short(string commit) => commit.Length > 7 ? commit[..7] : commit;
}
