using System.Text;

namespace sif.agent.Services;

/// <summary>
/// Detects substantial exact repetitions at the end of an incrementally received
/// text stream. The thresholds are deliberately conservative: ordinary repeated
/// words are ignored, while a phrase must repeat many times and a paragraph must
/// repeat at least four times before it is considered a generation loop.
/// Response text and tool-call arguments use <see cref="ForOutput"/>, because files
/// can legitimately contain long runs of identical rows, separators or zeros.
/// </summary>
internal sealed class StreamingLoopDetector
{
    internal const int MinimumPatternLength = 24;
    internal const int MinimumRepetitions = 4;
    internal const int MinimumRepeatedCharacters = 480;
    internal const int MinimumOutputRepetitions = 6;
    internal const int MinimumRepeatedOutputCharacters = 8192;

    private const int MaximumPatternLength = 4096;
    private const int MaximumBufferedCharacters = 32768;
    private const int ScanInterval = 64;

    private readonly StringBuilder _buffer = new();
    private readonly int _minimumRepetitions;
    private readonly int _minimumRepeatedCharacters;
    private readonly bool _ignoreWhitespace;
    private int _charactersSinceLastScan;

    internal StreamingLoopDetector()
        : this(MinimumRepetitions, MinimumRepeatedCharacters, ignoreWhitespace: true)
    {
    }

    private StreamingLoopDetector(int minimumRepetitions, int minimumRepeatedCharacters, bool ignoreWhitespace)
    {
        _minimumRepetitions = minimumRepetitions;
        _minimumRepeatedCharacters = minimumRepeatedCharacters;
        _ignoreWhitespace = ignoreWhitespace;
    }

    /// <summary>
    /// Creates a detector for response text or tool-call arguments. Whitespace counts
    /// here: endless blank output is a known way for tool-call JSON to run away.
    /// </summary>
    internal static StreamingLoopDetector ForOutput() =>
        new(MinimumOutputRepetitions, MinimumRepeatedOutputCharacters, ignoreWhitespace: false);

    internal StreamRepetition? Append(string text)
    {
        if (string.IsNullOrEmpty(text))
            return null;

        _buffer.Append(text);
        _charactersSinceLastScan += text.Length;

        if (_buffer.Length > MaximumBufferedCharacters)
            _buffer.Remove(0, _buffer.Length - MaximumBufferedCharacters);

        if (_buffer.Length < _minimumRepeatedCharacters ||
            _charactersSinceLastScan < ScanInterval)
        {
            return null;
        }

        _charactersSinceLastScan = 0;
        return FindRepeatedSuffix();
    }

    private StreamRepetition? FindRepeatedSuffix()
    {
        var text = _buffer.ToString();
        var maximumPatternLength = Math.Min(MaximumPatternLength, text.Length / _minimumRepetitions);

        for (var patternLength = MinimumPatternLength;
             patternLength <= maximumPatternLength;
             patternLength++)
        {
            var requiredRepetitions = Math.Max(
                _minimumRepetitions,
                (_minimumRepeatedCharacters + patternLength - 1) / patternLength);
            var requiredLength = patternLength * requiredRepetitions;
            if (requiredLength > text.Length)
                continue;

            var patternStart = text.Length - patternLength;
            var pattern = text.AsSpan(patternStart, patternLength);
            if (_ignoreWhitespace && IsWhitespaceOnly(pattern))
                continue;

            var repetitions = 1;
            var comparisonStart = patternStart - patternLength;
            while (comparisonStart >= 0 &&
                   text.AsSpan(comparisonStart, patternLength).SequenceEqual(pattern))
            {
                repetitions++;
                comparisonStart -= patternLength;
            }

            if (repetitions >= requiredRepetitions)
                return new StreamRepetition(patternLength, repetitions);
        }

        return null;
    }

    private static bool IsWhitespaceOnly(ReadOnlySpan<char> text)
    {
        foreach (var character in text)
        {
            if (!char.IsWhiteSpace(character))
                return false;
        }

        return true;
    }
}

internal readonly record struct StreamRepetition(int PatternLength, int Repetitions)
{
    internal int RepeatedCharacters => PatternLength * Repetitions;
}

internal sealed class GenerationLoopDetectedException(StreamRepetition repetition, string source)
    : InvalidOperationException(
        $"Sif stopped generation after detecting a repeating loop in the {source} " +
        $"({repetition.PatternLength:N0}-character sequence repeated {repetition.Repetitions:N0} times).")
{
}
