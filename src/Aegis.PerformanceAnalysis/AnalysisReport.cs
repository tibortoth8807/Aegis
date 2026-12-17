using System.Globalization;
using System.Text;

namespace Aegis.PerformanceAnalysis;

public sealed record ScenarioAnalysis(ScenarioVerdict Verdict, Explanation Explanation);

/// <summary>Markdown for the GitHub job summary: the statistical verdicts first, the explanation after, clearly labelled.</summary>
public static class AnalysisReport
{
    public static string ToMarkdown(IReadOnlyList<ScenarioAnalysis> analyses)
    {
        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        var confirmed = analyses.Sum(a => a.Verdict.Steps.Count(s => s.Verdict == Verdict.ConfirmedRegression));
        var suspected = analyses.Sum(a => a.Verdict.Steps.Count(s => s.Verdict == Verdict.SuspectedRegression));
        sb.AppendLine("## Performance regression analysis").AppendLine();
        sb.AppendLine(confirmed > 0 ? $"❌ **{confirmed} confirmed regression(s)**, {suspected} suspected."
            : suspected > 0 ? $"⚠️ No confirmed regression; {suspected} suspected (reported only)."
            : "✅ No regression.").AppendLine();

        foreach (var a in analyses)
        {
            var v = a.Verdict;
            sb.AppendLine(inv, $"### {v.Scenario}").AppendLine();
            sb.AppendLine(v.BaselineCommits.Count == 0
                ? "No baseline yet: this run becomes the first one."
                : $"Compared with {v.BaselineCommits.Count} earlier run(s): {string.Join(", ", v.BaselineCommits.Select(c => c.Length > 7 ? c[..7] : c))}.").AppendLine();
            sb.AppendLine("| Step | Baseline p95 | Current p95 | Change | p-value | Verdict |");
            sb.AppendLine("|---|---:|---:|---:|---:|---|");
            foreach (var s in v.Steps)
            {
                var change = double.IsNaN(s.Ratio) ? "–" : s.ChangePercent.ToString("+0;-0;0", inv) + " %";
                var p = double.IsNaN(s.PValue) ? "–" : s.PValue < 0.0001 ? "<0.0001" : s.PValue.ToString("0.0000", inv);
                sb.AppendLine(inv, $"| {s.Step} | {Ms(s.BaselineP95)} | {Ms(s.CurrentP95)} | {change} | {p} | {Label(s.Verdict)} |");
            }
            sb.AppendLine();

            var e = a.Explanation;
            if (e.Findings.Count > 0 || e.Warnings.Count > 0)
            {
                sb.AppendLine(inv, $"**Explanation** by `{e.Source}`{(e.ToolCalls > 0 ? $" ({e.ToolCalls} tool calls)" : "")}. Advisory: the verdicts above are computed by the statistics, not by the analyst.").AppendLine();
                sb.AppendLine(e.Summary).AppendLine();
                foreach (var f in e.Findings)
                {
                    var files = f.Files.Count > 0 ? " — " + string.Join(", ", f.Files.Select(x => $"`{x}`")) : "";
                    sb.AppendLine(inv, $"- **{f.Step}** ({(f.IsRealRegression ? "real" : "likely noise/environment")}, confidence {f.Confidence}): {f.Cause}{files}");
                }
                foreach (var w in e.Warnings) sb.AppendLine(inv, $"- _Guardrail:_ {w}");
                sb.AppendLine();
            }
        }
        return sb.ToString();
    }

    private static string Ms(double v) => double.IsNaN(v) ? "–" : v.ToString("0.0", CultureInfo.InvariantCulture) + " ms";

    private static string Label(Verdict v) => v switch
    {
        Verdict.ConfirmedRegression => "❌ confirmed regression",
        Verdict.SuspectedRegression => "⚠️ suspected",
        Verdict.Improvement => "✅ faster",
        Verdict.Inconclusive => "inconclusive",
        Verdict.New => "new step",
        _ => "no change",
    };
}
