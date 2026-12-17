using System.Globalization;
using System.Text.Json;

namespace Aegis.PerformanceAnalysis;

/// <summary>One load-test run of one scenario: the raw latencies of every step, so later runs can be compared statistically.</summary>
/// <param name="Commit">Git commit the run measured (GITHUB_SHA in CI, "local" otherwise).</param>
/// <param name="Environment">Where it ran, e.g. "in-process" or the URL of a deployed API. Only runs from the same environment are compared.</param>
public sealed record PerfRun(string Scenario, string Commit, DateTimeOffset RecordedAt, string Environment, IReadOnlyList<StepSamples> Steps)
{
    public StepSamples? Step(string name) => Steps.FirstOrDefault(s => s.Step == name);
}

/// <param name="Milliseconds">Latencies of the successful calls (possibly downsampled, see <see cref="Downsample"/>).</param>
/// <param name="Errors">Failed calls; they are not part of the latency statistics.</param>
public sealed record StepSamples(string Step, double[] Milliseconds, int Errors)
{
    /// <summary>Keeps at most <paramref name="max"/> values with an even stride, so files stay small and the result is deterministic.</summary>
    public static double[] Downsample(IReadOnlyList<double> values, int max = 5000)
    {
        if (values.Count <= max) return values.ToArray();
        var result = new double[max];
        for (var i = 0; i < max; i++) result[i] = values[(int)((long)i * values.Count / max)];
        return result;
    }
}

/// <summary>
/// Stores runs as JSON files: <c>{root}/{scenario}/{yyyyMMddHHmmss}-{commit}.json</c>.
/// In CI the folder is kept between workflow runs with actions/cache.
/// </summary>
public sealed class PerfRunStore(string root)
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = false };

    public string Root { get; } = root;

    public static string Slug(string scenario) => string.Concat(scenario.Where(char.IsLetterOrDigit)).ToLowerInvariant();

    public string Save(PerfRun run)
    {
        var dir = Path.Combine(Root, Slug(run.Scenario));
        Directory.CreateDirectory(dir);
        var commit = run.Commit.Length > 7 ? run.Commit[..7] : run.Commit;
        var path = Path.Combine(dir, $"{run.RecordedAt.UtcDateTime.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture)}-{commit}.json");
        File.WriteAllText(path, JsonSerializer.Serialize(run, Json));
        return path;
    }

    public static PerfRun Load(string path) =>
        JsonSerializer.Deserialize<PerfRun>(File.ReadAllText(path), Json) ?? throw new InvalidDataException($"Empty run file {path}.");

    /// <summary>Every run file directly in a folder (the output of one load-test job).</summary>
    public static IReadOnlyList<PerfRun> LoadFolder(string dir) =>
        Directory.Exists(dir) ? Directory.GetFiles(dir, "*.run.json").Order(StringComparer.Ordinal).Select(Load).ToList() : [];

    /// <summary>
    /// The latest <paramref name="count"/> runs of the scenario, newest last, from the same environment and not of the
    /// commit being judged (a re-run of the same commit is not a baseline for itself).
    /// </summary>
    public IReadOnlyList<PerfRun> Baseline(string scenario, string environment, string excludeCommit, int count)
    {
        var dir = Path.Combine(Root, Slug(scenario));
        if (!Directory.Exists(dir)) return [];
        return Directory.GetFiles(dir, "*.json")
            .Order(StringComparer.Ordinal)
            .Select(Load)
            .Where(r => r.Environment == environment && r.Commit != excludeCommit)
            .TakeLast(count)
            .ToList();
    }
}
