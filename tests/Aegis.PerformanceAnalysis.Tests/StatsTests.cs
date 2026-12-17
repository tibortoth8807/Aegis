namespace Aegis.PerformanceAnalysis.Tests;

[TestClass]
public class StatsTests
{
    [TestMethod]
    public void PercentileMatchesTheLoadTestReport()
    {
        double[] v = [10, 20, 30, 40, 50, 60, 70, 80, 90, 100];
        Assert.AreEqual(50, Stats.Percentile(v, 50));
        Assert.AreEqual(100, Stats.Percentile(v, 99));
        Assert.AreEqual(10, Stats.Percentile(v, 1));
    }

    [TestMethod]
    public void ErfcHasKnownValues()
    {
        Assert.AreEqual(1, Stats.Erfc(0), 1e-7);
        Assert.AreEqual(0.157299207, Stats.Erfc(1), 1e-6);
        Assert.AreEqual(1.842700793, Stats.Erfc(-1), 1e-6);
        Assert.AreEqual(0.05, Stats.UpperTail(1.644854), 1e-5);
    }

    [TestMethod]
    public void MannWhitneySeesAShiftAndNotItsAbsence()
    {
        var rng = new Random(1);
        var a = Synthetic.Latencies(rng, 300, 10);
        var same = Synthetic.Latencies(rng, 300, 10);
        var slower = Synthetic.Latencies(rng, 300, 13);

        Assert.IsTrue(Stats.MannWhitneyP(same, a) > 0.01, "same distribution should not be significant");
        Assert.IsTrue(Stats.MannWhitneyP(slower, a) < 1e-6, "30 % slower should be highly significant");
        Assert.IsTrue(Stats.MannWhitneyP(slower, a, greater: false) > 0.99, "and not significant in the other direction");
    }

    [TestMethod]
    public void MannWhitneyHandlesTies()
    {
        double[] a = [1, 1, 1, 2, 2, 2];
        double[] b = [1, 1, 1, 2, 2, 2];
        Assert.AreEqual(0.5, Stats.MannWhitneyP(a, b), 1e-6); // Erfc is an approximation (relative error up to 1.2e-7)
        Assert.AreEqual(1, Stats.MannWhitneyP([5, 5], [5, 5]), 1e-9);
    }

    [TestMethod]
    public void StudentTQuantiles()
    {
        Assert.AreEqual(3.747, Stats.StudentT99(4), 1e-3);
        Assert.AreEqual(2.457, Stats.StudentT99(30), 1e-3);
        Assert.AreEqual(2.33, Stats.StudentT99(1000), 0.01);
        Assert.IsTrue(double.IsPositiveInfinity(Stats.StudentT99(0)));
    }
}
