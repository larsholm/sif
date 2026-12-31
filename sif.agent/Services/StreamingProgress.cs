using System.Globalization;
using Spectre.Console;

namespace sif.agent.Services;

/// <summary>
/// Shows a live token counter on one terminal line while the model streams output
/// that is not printed: tool-call arguments, response text, and hidden reasoning.
/// It draws only when output arrives, so a counter that stops moving means the
/// provider has stopped sending.
/// </summary>
internal sealed class StreamingProgress : IDisposable
{
    internal static readonly TimeSpan InitialDelay = TimeSpan.FromSeconds(1);
    internal static readonly TimeSpan RefreshInterval = TimeSpan.FromMilliseconds(250);

    private const string ClearLineSequence = "\r\u001b[2K";
    private const int CharactersPerToken = 4;

    private readonly IAnsiConsole _console;
    private readonly TimeProvider _time;
    private readonly Func<bool> _isKeyboardInUse;
    private readonly CancellationToken _cancellationToken;
    private readonly bool _enabled;
    private long? _firstOutput;
    private long? _lastDraw;
    private long _deltas;
    private long _characters;
    private bool _drawn;
    private bool _lineOpen = true;

    public StreamingProgress(
        IAnsiConsole console,
        CancellationToken cancellationToken = default,
        TimeProvider? time = null,
        Func<bool>? isKeyboardInUse = null)
    {
        _console = console;
        _cancellationToken = cancellationToken;
        _time = time ?? TimeProvider.System;
        _isKeyboardInUse = isKeyboardInUse ?? (() => ChatControls.IsSteeringPromptShown || InteractivePrompt.IsActive);
        _enabled = console.Profile.Out.IsTerminal && console.Profile.Capabilities.Ansi;
    }

    /// <summary>
    /// Estimated output tokens. Local servers send one token per delta, while others
    /// batch several, so the larger of the delta count and a length estimate is used.
    /// </summary>
    internal long EstimatedTokens => Math.Max(_deltas, _characters / CharactersPerToken);

    /// <summary>Counts output that is also printed, without drawing the counter.</summary>
    public void CountVisible(string delta)
    {
        if (delta.Length == 0)
            return;

        _firstOutput ??= _time.GetTimestamp();
        _deltas++;
        _characters += delta.Length;
    }

    /// <summary>Counts output that is not printed, and refreshes the counter.</summary>
    public void CountHidden(string delta, string activity)
    {
        if (delta.Length == 0)
            return;

        CountVisible(delta);
        if (!_enabled || _cancellationToken.IsCancellationRequested)
            return;

        var elapsed = _time.GetElapsedTime(_firstOutput!.Value);
        if (elapsed < InitialDelay ||
            (_lastDraw is { } lastDraw && _time.GetElapsedTime(lastDraw) < RefreshInterval))
        {
            return;
        }

        lock (ChatControls.TerminalLineLock)
        {
            if (_isKeyboardInUse())
            {
                // The prompt has moved to a line of its own, which is not ours to clear.
                _drawn = false;
                _lineOpen = false;
                return;
            }

            if (_drawn)
                _console.Write(new ControlCode(ClearLineSequence));
            else if (_lineOpen)
                _console.WriteLine();

            _console.Write(new Text(Fit(Format(activity, elapsed)), new Style(decoration: Decoration.Dim)));
            _drawn = true;
            _lineOpen = false;
            _lastDraw = _time.GetTimestamp();
        }
    }

    /// <summary>
    /// Removes the counter so other output can be printed in its place.
    /// <paramref name="leavesLineOpen"/> says whether that output ends mid-line.
    /// </summary>
    public void BeforeVisibleOutput(bool leavesLineOpen)
    {
        Clear();
        _lineOpen = leavesLineOpen;
    }

    public void Dispose() => Clear();

    private void Clear()
    {
        if (!_drawn)
            return;

        lock (ChatControls.TerminalLineLock)
        {
            // After a cancel, or once a prompt is open, the cursor is no longer on
            // the counter's line and clearing would erase someone else's text.
            if (!_cancellationToken.IsCancellationRequested && !_isKeyboardInUse())
                _console.Write(new ControlCode(ClearLineSequence));
            _drawn = false;
        }
    }

    private string Format(string activity, TimeSpan elapsed)
    {
        var tokens = EstimatedTokens;
        return string.Create(CultureInfo.InvariantCulture,
            $"{activity}: ~{tokens:N0} tokens | {elapsed.TotalSeconds:F0}s | {tokens / elapsed.TotalSeconds:F0} tps");
    }

    // A wrapped line could not be cleared again, so keep it shorter than the terminal.
    private string Fit(string text)
    {
        var width = Math.Max(1, _console.Profile.Width - 1);
        return text.Length <= width ? text : text[..width];
    }
}
