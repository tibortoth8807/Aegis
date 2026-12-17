using Aegis.PerformanceAnalysis;

namespace Aegis.PerformanceAnalysis.Tests;

/// <summary>
/// Seeded, realistic-looking latencies: log-normal around a median (call-to-call noise), a rare slow tail
/// (GC pauses, cold caches) and one factor per run (the CI machine of that run).
/// </summary>
internal static class Synthetic
{
    public static double[] Latencies(Random rng, int n, double medianMs, double sigma = 0.35, double tail = 0.02)
    {
        var v = new double[n];
        for (var i = 0; i < n; i++)
        {
            var x = medianMs * Math.Exp(sigma * Normal(rng));
            if (rng.NextDouble() < tail) x *= 4 * (1 + rng.NextDouble());
            v[i] = Math.Round(x, 3);
        }
        return v;
    }

    public static double Normal(Random rng)
    {
        var u1 = 1 - rng.NextDouble();
        var u2 = rng.NextDouble();
        return Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2);
    }

    /// <param name="medians">Step name → median latency in ms.</param>
    /// <param name="slowdown">Step name → factor applied in this run (the injected regression).</param>
    /// <param name="runNoise">Standard deviation of the per-run machine factor (log scale).</param>
    public static PerfRun Run(string scenario, string commit, int seed, IReadOnlyDictionary<string, double> medians,
        IReadOnlyDictionary<string, double>? slowdown = null, double runNoise = 0.05, int samples = 300, double everything = 1)
    {
        var rng = new Random(seed);
        var machine = Math.Exp(runNoise * Normal(rng)) * everything;
        var steps = medians.Select(m => new StepSamples(m.Key,
            Latencies(rng, samples, m.Value * machine * (slowdown is not null && slowdown.TryGetValue(m.Key, out var f) ? f : 1)), 0)).ToList();
        return new PerfRun(scenario, commit, new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero).AddHours(seed % 1000), "in-process", steps);
    }

    public static List<PerfRun> Baseline(string scenario, int seed, IReadOnlyDictionary<string, double> medians, int runs = 5, double runNoise = 0.05) =>
        Enumerable.Range(0, runs).Select(i => Run(scenario, $"base{i:00}{seed:00000}", seed * 31 + i, medians, runNoise: runNoise)).ToList();

    public static readonly IReadOnlyDictionary<string, double> Browse = new Dictionary<string, double>
    {
        ["GET me/counters"] = 4,
        ["GET employees (page, search)"] = 12,
        ["GET employee detail"] = 6,
        ["GET my requests"] = 8,
        ["GET applications"] = 5,
        ["GET my trainings"] = 6,
        ["POST assistant"] = 15,
    };

    public static readonly IReadOnlyDictionary<string, double> Workflow = new Dictionary<string, double>
    {
        ["POST request"] = 20,
        ["POST cancel"] = 15,
    };
}
