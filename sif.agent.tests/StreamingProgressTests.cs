using System.Text;
using Spectre.Console;
using sif.agent.Services;
using Xunit;

namespace sif.agent.tests;

public sealed class StreamingProgressTests
{
    private const string ClearLine = "\r\u001b[2K";

    private readonly StringWriter _writer = new();
    private readonly ManualTime _time = new();
    private bool _keyboardInUse;

    [Fact]
    public void WaitsForInitialDelayThenRedrawsInPlace()
    {
        using var progress = Create();

        progress.CountHidden("abcd", "Writing edit arguments");
        Assert.Equal("", Output);

        _time.Advance(TimeSpan.FromSeconds(2));
        progress.CountHidden("abcd", "Writing edit arguments");
        Assert.Contains("Writing edit arguments: ~2 tokens | 2s | 1 tps", Output);
        Assert.DoesNotContain(ClearLine, Output);

        var drawn = Output;
        progress.CountHidden("abcd", "Writing edit arguments");
        Assert.Equal(drawn, Output); // Throttled.

        _time.Advance(StreamingProgress.RefreshInterval);
        progress.CountHidden("abcd", "Writing edit arguments");
        Assert.Contains(ClearLine, Output[drawn.Length..]);
        Assert.Contains("~4 tokens", Output[drawn.Length..]);
        Assert.DoesNotContain("\n", Output[drawn.Length..]);
    }

    [Fact]
    public void EstimatesTokensFromLengthWhenProviderBatchesDeltas()
    {
        using var progress = Create();

        progress.CountHidden(new string('x', 400), "Writing response");
        progress.CountVisible("one");

        Assert.Equal(100, progress.EstimatedTokens);
    }

    [Fact]
    public void ClearsCounterBeforeOtherOutputAndOnDispose()
    {
        var progress = Create();
        Draw(progress);

        progress.BeforeVisibleOutput(leavesLineOpen: false);
        Assert.EndsWith(ClearLine, Output);

        var cleared = Output;
        Draw(progress);
        Assert.DoesNotContain("\n", Output[cleared.Length..]);
        progress.Dispose();
        Assert.EndsWith(ClearLine, Output);
    }

    [Fact]
    public void StartsOnNewLineAfterOutputThatEndsMidLine()
    {
        using var progress = Create();
        progress.BeforeVisibleOutput(leavesLineOpen: true);

        Draw(progress);

        Assert.StartsWith("\n", Output.Replace("\r\n", "\n"));
    }

    [Fact]
    public void LeavesTerminalAloneWhileSteeringCommentIsTyped()
    {
        var progress = Create();
        Draw(progress);
        var before = Output;

        _keyboardInUse = true;
        Draw(progress);
        progress.Dispose();

        Assert.Equal(before, Output);
    }

    [Fact]
    public void LeavesTerminalAloneAfterCancellation()
    {
        using var cts = new CancellationTokenSource();
        var progress = Create(cancellationToken: cts.Token);
        Draw(progress);
        var before = Output;

        cts.Cancel();
        Draw(progress);
        progress.Dispose();

        Assert.Equal(before, Output);
    }

    [Fact]
    public void DrawsNothingWhenOutputIsRedirected()
    {
        using var progress = Create(isTerminal: false);

        Draw(progress);

        Assert.Equal("", Output);
        Assert.Equal(2, progress.EstimatedTokens);
    }

    [Fact]
    public void KeepsCounterOnOneTerminalLine()
    {
        using var progress = Create(width: 30);
        progress.BeforeVisibleOutput(leavesLineOpen: false);

        Draw(progress, "Writing mcp__a_very_long_server_name__and_tool arguments");

        var text = System.Text.RegularExpressions.Regex.Replace(Output, "\u001b\\[[0-9;]*[A-Za-z]", "");
        Assert.Equal(29, text.Length);
    }

    private string Output => _writer.ToString();

    private void Draw(StreamingProgress progress, string activity = "Writing response")
    {
        progress.CountVisible("a");
        _time.Advance(TimeSpan.FromSeconds(2));
        progress.CountHidden("b", activity);
    }

    private StreamingProgress Create(
        bool isTerminal = true,
        int width = 100,
        CancellationToken cancellationToken = default)
    {
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.Yes,
            ColorSystem = ColorSystemSupport.NoColors,
            Out = new FakeTerminal(_writer, isTerminal, width)
        });
        return new StreamingProgress(console, cancellationToken, _time, () => _keyboardInUse);
    }

    private sealed class FakeTerminal(TextWriter writer, bool isTerminal, int width) : IAnsiConsoleOutput
    {
        public TextWriter Writer => writer;
        public bool IsTerminal => isTerminal;
        public int Width => width;
        public int Height => 40;
        public void SetEncoding(Encoding encoding) { }
    }

    private sealed class ManualTime : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(TimeSpan by) => _ticks += by.Ticks;
    }
}
