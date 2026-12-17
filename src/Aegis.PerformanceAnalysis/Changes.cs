using System.Diagnostics;
using System.Globalization;

namespace Aegis.PerformanceAnalysis;

/// <param name="Added">Lines added; -1 for binary files.</param>
public sealed record ChangedFile(string Path, int Added, int Removed);

/// <summary>What changed in the code between the baseline and the measured commit. The AI analyst reads it through tools.</summary>
public interface IChangeSource
{
    /// <summary>Human-readable range, e.g. "a1b2c3d..e4f5a6b".</summary>
    string Range { get; }
    Task<IReadOnlyList<ChangedFile>> ChangedFilesAsync(CancellationToken ct);
    /// <summary>Unified diff of one file, possibly truncated.</summary>
    Task<string> DiffAsync(string path, CancellationToken ct);
}

/// <summary>Fixed changes, for tests, the evaluation set and when git is not available.</summary>
public sealed class StaticChangeSource(string range, IReadOnlyDictionary<string, string> diffs) : IChangeSource
{
    public static readonly StaticChangeSource None = new("(no changes)", new Dictionary<string, string>());

    public string Range { get; } = range;

    public Task<IReadOnlyList<ChangedFile>> ChangedFilesAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ChangedFile>>(diffs
            .Select(d => new ChangedFile(d.Key, Count(d.Value, '+'), Count(d.Value, '-')))
            .OrderBy(f => f.Path, StringComparer.Ordinal).ToList());

    public Task<string> DiffAsync(string path, CancellationToken ct) =>
        Task.FromResult(diffs.TryGetValue(path, out var d) ? d : $"(no changes in {path})");

    private static int Count(string diff, char sign) =>
        diff.Split('\n').Count(l => l.Length > 0 && l[0] == sign && !l.StartsWith(new string(sign, 3), StringComparison.Ordinal));
}

/// <summary>Reads the changes with the git command line. Needs the full history in CI (actions/checkout with fetch-depth: 0).</summary>
public sealed class GitChangeSource(string repository, string baseCommit, string headCommit, int maxDiffChars = 6000) : IChangeSource
{
    public string Range => $"{Short(baseCommit)}..{Short(headCommit)}";

    public async Task<IReadOnlyList<ChangedFile>> ChangedFilesAsync(CancellationToken ct)
    {
        var output = await GitAsync(ct, "diff", "--numstat", $"{baseCommit}..{headCommit}");
        var files = new List<ChangedFile>();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split('\t');
            if (parts.Length < 3) continue;
            files.Add(new ChangedFile(parts[2].Trim(), Parse(parts[0]), Parse(parts[1])));
        }
        return files;
    }

    public async Task<string> DiffAsync(string path, CancellationToken ct)
    {
        var diff = await GitAsync(ct, "diff", "--unified=5", $"{baseCommit}..{headCommit}", "--", path);
        return diff.Length <= maxDiffChars ? diff : diff[..maxDiffChars] + $"\n... (truncated, {diff.Length} characters in total)";
    }

    private static int Parse(string s) => int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : -1;

    private static string Short(string commit) => commit.Length > 7 ? commit[..7] : commit;

    private async Task<string> GitAsync(CancellationToken ct, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = repository, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("git could not be started.");
        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        if (process.ExitCode != 0) throw new InvalidOperationException($"git {string.Join(' ', args)} failed: {(await stderr).Trim()}");
        return await stdout;
    }
}
