using System.Globalization;
using System.Text;

namespace Aegis.PerformanceAnalysis.Tests.Eval;

/// <summary>
/// Evaluation of the analysts on injected regressions. The rule-based analyst always runs (it is the yardstick);
/// the AI analyst runs when a model is configured:
/// AEGIS_EVAL_PROVIDER=ollama|openai, AEGIS_EVAL_ENDPOINT, AEGIS_EVAL_MODEL, AEGIS_EVAL_API_KEY, AEGIS_EVAL_MIN_SCORE (default 0.7).
/// The scorecard goes to the test output, AEGIS_EVAL_OUT and the GitHub job summary.
/// </summary>
[TestClass]
public class AnalystEvaluationTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public void EveryCaseInjectsWhatItSays()
    {
        foreach (var c in EvalCase.All)
        {
            var v = c.Build().Verdict;
            if (c.ExpectedStep is not null)
            {
                Assert.IsTrue(v.Steps.Single(s => s.Step == c.ExpectedStep).IsRegression, $"{c}: the injected regression was not detected");
                Assert.IsFalse(v.Steps.Any(s => s.Step != c.ExpectedStep && s.Verdict == Verdict.ConfirmedRegression), $"{c}: another step was confirmed");
            }
            else if (c.Everything > 1)
                Assert.IsTrue(v.Steps.Count(s => s.IsRegression) >= 5, $"{c}: a machine 1.7x slower should flag most steps");
            else
                Assert.IsFalse(v.HasConfirmedRegression, $"{c}: noise confirmed as a regression");
        }
    }

    [TestMethod]
    public async Task RuleBasedAnalystScorecard()
    {
        var scores = await ScoreAsync(new RuleBasedExplainer());
        Report("rules", scores, null);

        // what the rules can and cannot do, pinned down
        Assert.AreEqual(EvalScoring.Max, scores.Single(s => s.Case.Name.StartsWith("Noise", StringComparison.Ordinal)).Points);
        Assert.AreEqual(EvalScoring.Max, scores.Single(s => s.Case.Name.StartsWith("Slower CI machine", StringComparison.Ordinal)).Points);
        Assert.IsFalse(scores.Single(s => s.Case.Name.StartsWith("Cause hidden", StringComparison.Ordinal)).Notes.Contains("step not called a real regression"));
        Assert.IsTrue(scores.Single(s => s.Case.Name.StartsWith("Cause hidden", StringComparison.Ordinal)).Notes.Contains("file not named"),
            "the rules match files by name, so a cause in TrainingService cannot be found for GET me/counters");
        Assert.IsTrue(scores.Where(s => s.Case.ExpectedStep is not null).All(s => s.Notes.Contains("root cause not named")),
            "the rules cannot read code");
    }

    [TestMethod]
    [TestCategory("AiEval")]
    public async Task AiAnalystScorecard()
    {
        var model = AnalystModel.FromEnvironment("AEGIS_EVAL_");
        if (model is null)
        {
            Assert.Inconclusive("Set AEGIS_EVAL_PROVIDER (ollama or openai) to evaluate the AI analyst.");
            return;
        }
        var minScore = double.TryParse(Environment.GetEnvironmentVariable("AEGIS_EVAL_MIN_SCORE"), NumberStyles.Float, CultureInfo.InvariantCulture, out var m) ? m : 0.7;
        var ai = await ScoreAsync(new LlmExplainer(model));
        var rules = await ScoreAsync(new RuleBasedExplainer());
        var ratio = Report(model.Name, ai, rules);
        Assert.IsTrue(ratio >= minScore, $"AI analyst scored {ratio:P0}, below {minScore:P0}");
    }

    private static async Task<List<EvalScore>> ScoreAsync(IRegressionExplainer explainer)
    {
        var scores = new List<EvalScore>();
        foreach (var c in EvalCase.All)
        {
            var context = c.Build();
            var explanation = await explainer.ExplainAsync(context, CancellationToken.None);
            var score = EvalScoring.Score(c, context, explanation);
            if (explanation.Source.EndsWith("(fallback)", StringComparison.Ordinal)) score = score with { Notes = [.. score.Notes, "model failed, fallback used"] };
            scores.Add(score);
        }
        return scores;
    }

    /// <returns>Share of the possible points.</returns>
    private double Report(string name, List<EvalScore> scores, List<EvalScore>? yardstick)
    {
        var inv = CultureInfo.InvariantCulture;
        var total = scores.Sum(s => s.Points);
        var max = scores.Sum(s => s.Max);
        var sb = new StringBuilder();
        sb.AppendLine(inv, $"### Analyst evaluation: `{name}` scored {total}/{max} ({(double)total / max:P0})").AppendLine();
        sb.AppendLine(yardstick is null ? "| Case | Score | Missed |" : "| Case | Score | Rules | Missed |");
        sb.AppendLine(yardstick is null ? "|---|---:|---|" : "|---|---:|---:|---|");
        for (var i = 0; i < scores.Count; i++)
        {
            var s = scores[i];
            var missed = s.Notes.Count == 0 ? "–" : string.Join("; ", s.Notes);
            sb.AppendLine(yardstick is null
                ? string.Create(inv, $"| {s.Case.Name} | {s.Points}/{s.Max} | {missed} |")
                : string.Create(inv, $"| {s.Case.Name} | {s.Points}/{s.Max} | {yardstick[i].Points}/{yardstick[i].Max} | {missed} |"));
        }
        var md = sb.ToString();
        TestContext.WriteLine(md);
        var outDir = Environment.GetEnvironmentVariable("AEGIS_EVAL_OUT");
        if (!string.IsNullOrEmpty(outDir))
        {
            Directory.CreateDirectory(outDir);
            File.WriteAllText(Path.Combine(outDir, $"eval-{string.Concat(name.Where(char.IsLetterOrDigit))}.md"), md);
        }
        var summary = Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY");
        if (!string.IsNullOrEmpty(summary)) File.AppendAllText(summary, md + Environment.NewLine);
        return (double)total / max;
    }
}
