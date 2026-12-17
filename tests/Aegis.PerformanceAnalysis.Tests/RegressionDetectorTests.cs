namespace Aegis.PerformanceAnalysis.Tests;

[TestClass]
public class RegressionDetectorTests
{
    private static readonly Dictionary<string, double> One = new() { ["GET employees"] = 12 };
    private readonly RegressionDetector _detector = new();

    private static StepVerdict Single(ScenarioVerdict v) => v.Steps.Single();

    [TestMethod]
    public void SameCodeIsNoChange()
    {
        var baseline = Synthetic.Baseline("s", 1, One);
        var current = Synthetic.Run("s", "head", 99, One);
        Assert.AreEqual(Verdict.NoChange, Single(_detector.Analyze(current, baseline)).Verdict);
    }

    [TestMethod]
    public void ThreeTimesSlowerIsConfirmed()
    {
        var baseline = Synthetic.Baseline("s", 2, One);
        var current = Synthetic.Run("s", "head", 98, One, slowdown: new Dictionary<string, double> { ["GET employees"] = 3 });
        var v = Single(_detector.Analyze(current, baseline));
        Assert.AreEqual(Verdict.ConfirmedRegression, v.Verdict, v.Reason);
        Assert.IsTrue(v.Ratio > 2.3 && v.Ratio < 3.8, $"ratio {v.Ratio}");
        Assert.IsTrue(v.PValue < 1e-6);
        Assert.IsNotNull(v.P95Limit);
        Assert.IsTrue(_detector.Analyze(current, baseline).HasConfirmedRegression);
    }

    [TestMethod]
    public void WithTwoBaselineRunsARegressionIsOnlySuspected()
    {
        var baseline = Synthetic.Baseline("s", 3, One, runs: 2);
        var current = Synthetic.Run("s", "head", 97, One, slowdown: new Dictionary<string, double> { ["GET employees"] = 3 });
        var v = Single(_detector.Analyze(current, baseline));
        Assert.AreEqual(Verdict.SuspectedRegression, v.Verdict);
        Assert.IsNull(v.P95Limit);
        StringAssert.Contains(v.Reason, "run-to-run noise is unknown");
    }

    [TestMethod]
    public void TwiceAsFastIsAnImprovement()
    {
        var baseline = Synthetic.Baseline("s", 4, One);
        var current = Synthetic.Run("s", "head", 96, One, slowdown: new Dictionary<string, double> { ["GET employees"] = 0.5 });
        Assert.AreEqual(Verdict.Improvement, Single(_detector.Analyze(current, baseline)).Verdict);
    }

    [TestMethod]
    public void NewStepsAndTinySamplesAreNotJudged()
    {
        var baseline = Synthetic.Baseline("s", 5, One);
        var current = Synthetic.Run("s", "head", 95, new Dictionary<string, double> { ["GET employees"] = 12, ["GET new thing"] = 5 });
        var verdict = _detector.Analyze(current, baseline);
        Assert.AreEqual(Verdict.New, verdict.Steps.Single(s => s.Step == "GET new thing").Verdict);

        var tiny = Synthetic.Run("s", "head", 94, One, samples: 10);
        Assert.AreEqual(Verdict.Inconclusive, Single(_detector.Analyze(tiny, baseline)).Verdict);
    }

    [TestMethod]
    public void AFastStepGettingAMillisecondSlowerIsNotReported()
    {
        // 0.5 ms -> 1 ms doubles the latency, but nobody should be woken up for half a millisecond
        var fast = new Dictionary<string, double> { ["GET health"] = 0.5 };
        var baseline = Synthetic.Baseline("s", 6, fast);
        var current = Synthetic.Run("s", "head", 93, fast, slowdown: new Dictionary<string, double> { ["GET health"] = 2 });
        Assert.AreEqual(Verdict.NoChange, Single(_detector.Analyze(current, baseline)).Verdict);
    }

    /// <summary>The calibration from the docs, checked: noisy CI runs without a code change must rarely fail the build.</summary>
    [TestMethod]
    public void FalseConfirmationsAreRareUnderRunToRunNoise()
    {
        var confirmed = 0;
        const int trials = 200;
        for (var seed = 1; seed <= trials; seed++)
        {
            var baseline = Synthetic.Baseline("s", seed, One, runNoise: 0.10);
            var current = Synthetic.Run("s", "head", 10_000 + seed, One, runNoise: 0.10);
            if (Single(_detector.Analyze(current, baseline)).Verdict == Verdict.ConfirmedRegression) confirmed++;
        }
        Assert.IsTrue(confirmed <= trials * 5 / 100, $"{confirmed} of {trials} noise-only runs were confirmed as regressions");
    }

    [TestMethod]
    public void ADoubledLatencyIsUsuallyCaught()
    {
        var caught = 0;
        const int trials = 200;
        var slowdown = new Dictionary<string, double> { ["GET employees"] = 2 };
        for (var seed = 1; seed <= trials; seed++)
        {
            var baseline = Synthetic.Baseline("s", seed, One, runNoise: 0.10);
            var current = Synthetic.Run("s", "head", 20_000 + seed, One, slowdown, runNoise: 0.10);
            if (Single(_detector.Analyze(current, baseline)).IsRegression) caught++;
        }
        Assert.IsTrue(caught >= trials * 95 / 100, $"only {caught} of {trials} doubled latencies were reported");
    }
}
