using sif.agent;
using sif.agent.Services;
using Xunit;

namespace sif.agent.tests;

public sealed class ToolLoopDetectorTests
{
    private const string DiagnosticScript =
        "const eps=0.05, eps2=eps*eps;\nfunction K(x,y){return 1/Math.sqrt(x*x+y*y+eps2);}\n" +
        "function buildJet(Rx,Ry,p){ /* coefficient builder under test */ const A=Rx*Rx+Ry*Ry+eps2; return [A]; }\n" +
        "const h=2e-4; let worst=0, cases=0;\n" +
        "for(const [Rx,Ry] of [[0.4,0.3],[0.7,-0.2],[0.15,0.6],[-0.5,-0.5],[0.9,0.02]]){ cases++; }\n" +
        "console.log('CORRECTED jet WORST err vs FD over',cases,'cases:',worst.toExponential(2));";

    private const string UnchangedResult = "CORRECTED jet WORST err vs FD over 25 cases: 5.62e+0";

    private static string RerunUnderNewName(string suffix) =>
        $"{{\"command\":\"cat > /tmp/diagtail{suffix}.js <<'EOF'\\n{DiagnosticScript}\\nEOF\\nnode /tmp/diagtail{suffix}.js\"}}";

    [Fact]
    public void DetectsSameExperimentRerunUnderNewFileNames()
    {
        // The qwen4-35b session: the same script, written to a new file name
        // each round, giving the same result every time.
        var detector = new ToolLoopDetector();
        var suffixes = new[] { "G", "H", "I", "J", "K" };
        ToolLoop? loop = null;
        var calls = 0;

        foreach (var suffix in suffixes)
        {
            calls++;
            loop = detector.Record("bash", RerunUnderNewName(suffix), UnchangedResult);
            if (loop is not null)
                break;
        }

        Assert.NotNull(loop);
        Assert.Equal(ToolLoopDetector.SingleCallRepetitions, calls);
        Assert.Equal(1, loop.Period);
        Assert.Contains("5.62e+0", loop.BuildNudge());
    }

    [Fact]
    public void DetectsWriteThenRunCycle()
    {
        var detector = new ToolLoopDetector();
        ToolLoop? loop = null;
        var calls = 0;

        for (var round = 0; round < 5 && loop is null; round++)
        {
            calls++;
            loop = detector.Record("write", "{\"path\":\"/tmp/check.js\",\"content\":\"console.log(1)\"}", "Wrote /tmp/check.js (14 chars).");
            if (loop is not null)
                break;
            calls++;
            loop = detector.Record("bash", "{\"command\":\"node /tmp/check.js\"}", "check failed: expected 2, got 1");
        }

        Assert.NotNull(loop);
        Assert.Equal(2, loop.Period);
        Assert.Equal(ToolLoopDetector.CycleRepetitions * 2, calls);
    }

    [Fact]
    public void IgnoresSameCallWhenResultChanges()
    {
        var detector = new ToolLoopDetector();

        for (var i = 0; i < 10; i++)
            Assert.Null(detector.Record("bash", "{\"command\":\"dotnet test\"}", $"Failed: {10 - i} tests failing out of 40"));
    }

    [Fact]
    public void IgnoresDifferentCallsWithSameResult()
    {
        var detector = new ToolLoopDetector();
        var commands = new[]
        {
            "{\"command\":\"grep -rn TODO src\"}",
            "{\"command\":\"cat README.md | head -40\"}",
            "{\"command\":\"ls -la /home/lars/source/project/tests\"}",
            "{\"command\":\"git log --oneline -20\"}",
            "{\"command\":\"find . -name '*.csproj'\"}",
        };

        foreach (var command in commands)
            Assert.Null(detector.Record("bash", command, "No matches found in the searched files."));
    }

    [Fact]
    public void IgnoresRepeatedEmptyResultsFromMutatingCommands()
    {
        // sed -i edits differ slightly, succeed silently, and make progress.
        var detector = new ToolLoopDetector();

        for (var i = 0; i < 8; i++)
            Assert.Null(detector.Record("bash", $"{{\"command\":\"sed -i 's/oldName{i}/newName{i}/' src/app.js\"}}", ""));
    }

    [Fact]
    public void SleepBetweenChecksIsNotALoop()
    {
        var detector = new ToolLoopDetector();

        for (var i = 0; i < 8; i++)
        {
            Assert.Null(detector.Record("bash", "{\"command\":\"curl -s localhost:8080/health\"}", "service is still starting up"));
            Assert.Null(detector.Record("sleep", "{\"seconds\":5}", "Slept for 5 seconds."));
        }
    }

    [Fact]
    public void ResetRequiresAFullRepeatBeforeReportingAgain()
    {
        var detector = new ToolLoopDetector();
        ToolLoop? loop = null;
        for (var i = 0; i < ToolLoopDetector.SingleCallRepetitions; i++)
            loop = detector.Record("bash", RerunUnderNewName("A"), UnchangedResult);
        Assert.NotNull(loop);

        detector.Reset();

        for (var i = 1; i < ToolLoopDetector.SingleCallRepetitions; i++)
            Assert.Null(detector.Record("bash", RerunUnderNewName("A"), UnchangedResult));
        Assert.NotNull(detector.Record("bash", RerunUnderNewName("A"), UnchangedResult));
    }

    [Fact]
    public void CancelledTurnWithProgressKeepsRequestAndToolResults()
    {
        var history = new List<ChatMessage>
        {
            new("system", "You are Sif."),
            new("user", "Build the FMM gravity lab."),
            new("assistant", "Tool call from prior turn: write with arguments: {}\nResult:\nWrote fmm-gravity-lab.html"),
            new("assistant", "Tool call from prior turn: bash with arguments: {}\nResult:\nok"),
        };

        var kept = AgentApp.ApplyCancelledTurn(history, turnMadeProgress: true);

        Assert.True(kept);
        Assert.Equal(4, history.Count);
        Assert.Equal("Build the FMM gravity lab.", history[1].Content);
    }

    [Fact]
    public void CancelledTurnWithoutProgressWithdrawsTheMessage()
    {
        var history = new List<ChatMessage>
        {
            new("system", "You are Sif."),
            new("user", "First task."),
            new("assistant", "Done."),
            new("user", "Second task."),
        };

        var kept = AgentApp.ApplyCancelledTurn(history, turnMadeProgress: false);

        Assert.False(kept);
        Assert.Equal(3, history.Count);
        Assert.Equal("Done.", history[^1].Content);
    }
}
