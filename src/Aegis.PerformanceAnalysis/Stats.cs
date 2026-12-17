namespace Aegis.PerformanceAnalysis;

/// <summary>The few statistics the detector needs, written out so they can be read and tested (no external library).</summary>
public static class Stats
{
    /// <summary>Nearest-rank percentile of SORTED values, the same definition as the load-test report.</summary>
    public static double Percentile(double[] sorted, double p)
    {
        if (sorted.Length == 0) return double.NaN;
        var rank = (int)Math.Ceiling(p / 100 * sorted.Length);
        return sorted[Math.Clamp(rank - 1, 0, sorted.Length - 1)];
    }

    /// <summary>Percentile of values in any order (sorts a copy).</summary>
    public static double PercentileOfUnsorted(IEnumerable<double> values, double p) => Percentile(values.Order().ToArray(), p);

    public static double Mean(IReadOnlyList<double> v) => v.Count == 0 ? double.NaN : v.Average();

    /// <summary>Sample standard deviation (n - 1).</summary>
    public static double StdDev(IReadOnlyList<double> v)
    {
        if (v.Count < 2) return 0;
        var m = v.Average();
        return Math.Sqrt(v.Sum(x => (x - m) * (x - m)) / (v.Count - 1));
    }

    /// <summary>
    /// One-sided Mann-Whitney U test: the probability of seeing <paramref name="current"/> this much larger than
    /// <paramref name="baseline"/> if both came from the same distribution. Normal approximation with tie correction,
    /// accurate for the sample sizes of a load test (hundreds per step).
    /// </summary>
    /// <param name="greater">True: tests "current is slower". False: "current is faster".</param>
    public static double MannWhitneyP(IReadOnlyList<double> current, IReadOnlyList<double> baseline, bool greater = true)
    {
        int n1 = current.Count, n2 = baseline.Count;
        if (n1 == 0 || n2 == 0) return 1;
        var all = new (double Value, bool Current)[n1 + n2];
        for (var i = 0; i < n1; i++) all[i] = (current[i], true);
        for (var i = 0; i < n2; i++) all[n1 + i] = (baseline[i], false);
        Array.Sort(all, (a, b) => a.Value.CompareTo(b.Value));

        double rankSumCurrent = 0, tieTerm = 0;
        for (var i = 0; i < all.Length;)
        {
            var j = i;
            while (j + 1 < all.Length && all[j + 1].Value == all[i].Value) j++;
            var rank = (i + j) / 2.0 + 1;
            for (var k = i; k <= j; k++)
                if (all[k].Current) rankSumCurrent += rank;
            double t = j - i + 1;
            tieTerm += t * t * t - t;
            i = j + 1;
        }

        var u = rankSumCurrent - n1 * (n1 + 1) / 2.0;
        var mu = n1 * (double)n2 / 2;
        double n = n1 + n2;
        var variance = n1 * (double)n2 / 12 * (n + 1 - tieTerm / (n * (n - 1)));
        if (variance <= 0) return 1;
        var z = (u - mu) / Math.Sqrt(variance);
        return greater ? UpperTail(z) : UpperTail(-z);
    }

    /// <summary>P(Z &gt; z) for a standard normal variable.</summary>
    public static double UpperTail(double z) => 0.5 * Erfc(z / Math.Sqrt(2));

    /// <summary>Complementary error function (Numerical Recipes erfcc, relative error below 1.2e-7).</summary>
    public static double Erfc(double x)
    {
        var z = Math.Abs(x);
        var t = 1 / (1 + 0.5 * z);
        var r = t * Math.Exp(-z * z - 1.26551223 + t * (1.00002368 + t * (0.37409196 + t * (0.09678418 + t * (-0.18628806 +
                t * (0.27886807 + t * (-1.13520398 + t * (1.48851587 + t * (-0.82215223 + t * 0.17087277)))))))));
        return x >= 0 ? r : 2 - r;
    }

    private static readonly double[] T99 =
    [
        31.821, 6.965, 4.541, 3.747, 3.365, 3.143, 2.998, 2.896, 2.821, 2.764,
        2.718, 2.681, 2.650, 2.624, 2.602, 2.583, 2.567, 2.552, 2.539, 2.528,
        2.518, 2.508, 2.500, 2.492, 2.485, 2.479, 2.473, 2.467, 2.462, 2.457,
    ];

    /// <summary>One-sided 99% quantile of Student's t distribution.</summary>
    public static double StudentT99(int degreesOfFreedom) =>
        degreesOfFreedom < 1 ? double.PositiveInfinity
        : degreesOfFreedom <= T99.Length ? T99[degreesOfFreedom - 1]
        : 2.326 + 2.7 / degreesOfFreedom;
}
