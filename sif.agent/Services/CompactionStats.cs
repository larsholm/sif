using System.Diagnostics;

namespace sif.agent.Services;

/// <summary>
/// Collects the compactions performed during one turn for the end-of-turn stats.
/// </summary>
internal sealed class CompactionStats
{
    private readonly List<(int Before, int After)> _historyTokens = [];
    private TimeSpan _elapsed;

    /// <summary>
    /// Run <paramref name="compact"/> and record it if it compacted the history.
    /// </summary>
    public async Task<bool> TrackAsync(
        HistoryCompaction compact,
        bool force,
        Func<int> estimateHistoryTokens,
        CancellationToken cancellationToken)
    {
        var before = estimateHistoryTokens();
        var sw = Stopwatch.StartNew();
        if (!await compact(force, cancellationToken))
            return false;

        Record(before, estimateHistoryTokens(), sw.Elapsed);
        return true;
    }

    internal void Record(int tokensBefore, int tokensAfter, TimeSpan elapsed)
    {
        _historyTokens.Add((tokensBefore, tokensAfter));
        _elapsed += elapsed;
    }

    /// <summary>The stats line, or null if nothing was compacted.</summary>
    public string? Format()
    {
        if (_historyTokens.Count == 0)
            return null;

        var count = _historyTokens.Count == 1 ? "1 time" : $"{_historyTokens.Count:N0} times";
        var reductions = string.Join(", ", _historyTokens.Select(t => FormatReduction(t.Before, t.After)));
        return $"compacted {count} in {AgentClient.FormatDuration(_elapsed)} | history {reductions} tokens";
    }

    internal static string FormatReduction(int tokensBefore, int tokensAfter) =>
        $"~{tokensBefore:N0} → ~{tokensAfter:N0}";
}
