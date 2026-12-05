using System.Security.Cryptography;
using System.Text;

namespace sif.agent.Services;

/// <summary>
/// Detects an agent that keeps repeating the same tool calls and getting the
/// same results back: a loop across model rounds, which the streaming
/// reasoning detector cannot see because each round's reasoning is new text.
///
/// Two calls are "the same" when they use the same tool, their arguments are
/// identical or nearly so (a model rerunning one experiment often renames its
/// scratch file each round), and their raw results are identical. A cycle of
/// one to <see cref="MaximumCyclePeriod"/> calls counts as a loop once it has
/// repeated enough times in a row: <see cref="SingleCallRepetitions"/> for one
/// call, <see cref="CycleRepetitions"/> for a longer cycle (write → run).
///
/// Mutating commands with no output (sed -i, git add) repeat empty results
/// while making progress, so a cycle needs at least one substantial result.
/// The sleep tool marks deliberate waiting and clears the record, so polling
/// with sleeps between checks is not a loop.
/// </summary>
internal sealed class ToolLoopDetector
{
    internal const int SingleCallRepetitions = 4;
    internal const int CycleRepetitions = 3;
    internal const int MaximumCyclePeriod = 3;
    internal const int MinimumSubstantialResultCharacters = 16;
    internal const double ArgumentSimilarityThreshold = 0.9;

    private const int MaximumComparedArgumentCharacters = 16384;
    private const int MaximumExcerptCharacters = 300;
    private const int MaximumEntries = SingleCallRepetitions * MaximumCyclePeriod;

    private readonly List<Entry> _entries = [];

    private sealed record Entry(
        string Tool,
        string Arguments,
        Dictionary<string, int> ArgumentTrigrams,
        string ResultHash,
        string ResultExcerpt,
        bool HasSubstantialResult);

    /// <summary>
    /// Record a completed tool call and return the loop it completes, if any.
    /// </summary>
    internal ToolLoop? Record(string tool, string argumentsJson, string result)
    {
        if (tool.Equals("sleep", StringComparison.OrdinalIgnoreCase))
        {
            _entries.Clear();
            return null;
        }

        var normalizedResult = NormalizeWhitespace(result);
        var arguments = argumentsJson.Length > MaximumComparedArgumentCharacters
            ? argumentsJson[..MaximumComparedArgumentCharacters]
            : argumentsJson;

        _entries.Add(new Entry(
            tool,
            arguments,
            CountTrigrams(arguments),
            Hash(normalizedResult),
            Excerpt(normalizedResult),
            normalizedResult.Length >= MinimumSubstantialResultCharacters));

        if (_entries.Count > MaximumEntries)
            _entries.RemoveRange(0, _entries.Count - MaximumEntries);

        for (var period = 1; period <= MaximumCyclePeriod; period++)
        {
            var requiredRepetitions = period == 1 ? SingleCallRepetitions : CycleRepetitions;
            var repetitions = CountTrailingRepetitions(period);
            if (repetitions < requiredRepetitions)
                continue;

            var cycle = _entries.Skip(_entries.Count - period).ToList();
            if (!cycle.Any(entry => entry.HasSubstantialResult))
                continue;

            return new ToolLoop(
                period,
                repetitions,
                cycle.Select(entry => entry.Tool).ToArray(),
                cycle.Where(entry => entry.HasSubstantialResult).Select(entry => entry.ResultExcerpt).First());
        }

        return null;
    }

    /// <summary>
    /// Forget recorded calls, so a loop must repeat in full again before it is
    /// reported again.
    /// </summary>
    internal void Reset() => _entries.Clear();

    /// <summary>
    /// How many whole times the last <paramref name="period"/> calls appear in
    /// a row at the end of the record.
    /// </summary>
    private int CountTrailingRepetitions(int period)
    {
        if (_entries.Count < period)
            return 0;

        var matching = 0;
        for (var i = _entries.Count - 1; i - period >= 0; i--)
        {
            if (!IsSameCall(_entries[i], _entries[i - period]))
                break;
            matching++;
        }

        return 1 + matching / period;
    }

    private static bool IsSameCall(Entry a, Entry b)
    {
        if (!a.Tool.Equals(b.Tool, StringComparison.Ordinal) ||
            !a.ResultHash.Equals(b.ResultHash, StringComparison.Ordinal))
        {
            return false;
        }

        return a.Arguments.Equals(b.Arguments, StringComparison.Ordinal) ||
               ArgumentSimilarity(a, b) >= ArgumentSimilarityThreshold;
    }

    /// <summary>
    /// Dice coefficient over character trigram multisets: near 1 when two
    /// argument strings differ only in a few characters, such as a file name.
    /// </summary>
    private static double ArgumentSimilarity(Entry a, Entry b)
    {
        var shorter = Math.Min(a.Arguments.Length, b.Arguments.Length);
        var longer = Math.Max(a.Arguments.Length, b.Arguments.Length);
        if (longer == 0 || (double)shorter / longer < ArgumentSimilarityThreshold)
            return 0;

        var (small, large) = a.ArgumentTrigrams.Count <= b.ArgumentTrigrams.Count
            ? (a.ArgumentTrigrams, b.ArgumentTrigrams)
            : (b.ArgumentTrigrams, a.ArgumentTrigrams);

        var shared = 0;
        foreach (var (trigram, count) in small)
        {
            if (large.TryGetValue(trigram, out var otherCount))
                shared += Math.Min(count, otherCount);
        }

        var total = a.ArgumentTrigrams.Values.Sum() + b.ArgumentTrigrams.Values.Sum();
        return total == 0 ? 0 : 2.0 * shared / total;
    }

    private static Dictionary<string, int> CountTrigrams(string text)
    {
        var trigrams = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i + 3 <= text.Length; i++)
        {
            var trigram = text.Substring(i, 3);
            trigrams[trigram] = trigrams.GetValueOrDefault(trigram) + 1;
        }

        return trigrams;
    }

    private static string NormalizeWhitespace(string text) =>
        string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static string Hash(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static string Excerpt(string text) =>
        text.Length <= MaximumExcerptCharacters ? text : text[..MaximumExcerptCharacters] + "…";
}

/// <summary>
/// A cycle of <paramref name="Period"/> tool calls that repeated
/// <paramref name="Repetitions"/> times in a row with unchanged results.
/// </summary>
internal sealed record ToolLoop(int Period, int Repetitions, string[] Tools, string ResultExcerpt)
{
    internal string Describe() => Period == 1
        ? $"the same {Tools[0]} call {Repetitions:N0} times in a row"
        : $"the same {Period:N0}-call cycle ({string.Join(" → ", Tools)}) {Repetitions:N0} times in a row";

    /// <summary>
    /// Message added to the conversation the first time a loop is detected.
    /// </summary>
    internal string BuildNudge() =>
        $"Sif loop guard: you have made {Describe()}, and the result was the same every time:\n" +
        $"{ResultExcerpt}\n\n" +
        "Running it again will not change the outcome. Stop and work out why the result does not change: " +
        "check that what you are changing is actually what runs, check that the test or check itself is correct, " +
        "and read the output you already have closely, including values that are zero or missing. " +
        "Then take a different next step. If you are waiting for something external to change, " +
        "use the sleep tool between checks.";
}

/// <summary>
/// The agent kept repeating the same tool calls after the loop guard's nudge.
/// The turn stops; the task and completed tool results stay in history.
/// </summary>
internal sealed class ToolLoopDetectedException(ToolLoop loop)
    : InvalidOperationException(
        $"Sif stopped the task: the model made {loop.Describe()} with an unchanged result, " +
        "even after being told it was looping.")
{
    internal ToolLoop Loop { get; } = loop;
}
