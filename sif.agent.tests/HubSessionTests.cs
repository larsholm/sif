using sif.agent.Services;
using sif.hub;
using Xunit;

namespace sif.agent.tests;

/// <summary>What a session tells the hub, and what it accepts from it.</summary>
public sealed class HubSessionTests : IDisposable
{
    private static readonly ConversationSession Session = new("chat_1", "", "", "active", 0, "Title", "model", Title: "Title");

    public HubSessionTests()
    {
        Dispose();
        SessionFeed.Enable();
    }

    public void Dispose()
    {
        SessionFeed.Reset();
        RemoteControl.Reset();
    }

    private static List<ChatMessage> Messages(int count) =>
        Enumerable.Range(0, count).Select(i => new ChatMessage(i % 2 == 0 ? "user" : "assistant", $"message {i}")).ToList();

    /// <summary>Applies updates the way the hub does.</summary>
    private static void Apply(List<HubItem> items, IEnumerable<HubUpdate> updates)
    {
        foreach (var update in updates.Where(update => update.Keep is not null))
        {
            Assert.InRange(update.Keep!.Value, 0, items.Count);
            items.RemoveRange(update.Keep.Value, items.Count - update.Keep.Value);
            items.AddRange(update.Items!);
        }
    }

    [Fact]
    public void HubTranscriptFollowsHistoryThatGrowsRollsBackAndIsCompacted()
    {
        var cursor = new SessionFeed.Cursor();
        var shown = new List<HubItem>();
        void Check(List<ChatMessage> history)
        {
            SessionFeed.Publish(history, Session);
            Apply(shown, cursor.TakeUpdates());
            Assert.Equal(history.Where(message => message.Role != "system").TakeLast(shown.Count).Select(message => message.Content), shown.Select(item => item.Text));
        }

        var history = Messages(45);
        history.Insert(0, new ChatMessage("system", "prompt"));
        Check(history);
        Assert.Equal(45, shown.Count);

        history.Add(new ChatMessage("user", "more"));
        SessionFeed.Publish(history, Session);
        var update = Assert.Single(cursor.TakeUpdates(), update => update.Keep is not null);
        Assert.Equal(45, update.Keep);
        Assert.Single(update.Items!);
        Apply(shown, [update]);

        history.RemoveRange(40, history.Count - 40);
        Check(history);
        history = [new ChatMessage("system", "prompt and summary"), .. history.TakeLast(5)];
        Check(history);
        Assert.Equal(5, shown.Count);
        Check([]);
        Assert.Empty(shown);
    }

    [Fact]
    public void LongHistoriesSendOnlyTheEnd()
    {
        var cursor = new SessionFeed.Cursor();
        var shown = new List<HubItem>();
        var history = Messages(1000);
        SessionFeed.Publish(history, Session);
        Apply(shown, cursor.TakeUpdates());
        Assert.Equal(SessionFeed.MaxItems, shown.Count);
        Assert.Equal("message 999", shown[^1].Text);

        for (var i = 0; i < 700; i++)
        {
            history.Add(new ChatMessage("user", $"later {i}"));
            SessionFeed.Publish(history, Session);
            Apply(shown, cursor.TakeUpdates());
            Assert.Equal($"later {i}", shown[^1].Text);
            Assert.True(shown.Count <= SessionFeed.MaxItems * 2);
        }
    }

    [Fact]
    public void NewConnectionReplacesWhatTheHubStillHas()
    {
        SessionFeed.Publish([], Session);
        var update = Assert.Single(new SessionFeed.Cursor().TakeUpdates(), update => update.Keep is not null);
        Assert.Equal(0, update.Keep);
        Assert.Empty(update.Items!);
    }

    [Fact]
    public void LiveTextIsSentInPiecesAndClearedByTheHistory()
    {
        var cursor = new SessionFeed.Cursor();
        var text = "";
        var kind = "";
        void Take()
        {
            foreach (var live in cursor.TakeUpdates().Select(update => update.Live).OfType<HubLive>())
            {
                text = text[..live.Start] + live.Text;
                kind = live.Kind;
            }
        }

        SessionFeed.Thinking("Let me ");
        Take();
        SessionFeed.Thinking("see");
        Take();
        Assert.Equal(("thinking", "Let me see"), (kind, text));

        SessionFeed.Writing("Done");
        Take();
        Assert.Equal(("text", "Done"), (kind, text));

        var all = "Done";
        for (var i = 0; i < 3000; i++)
        {
            SessionFeed.Writing($"word{i} ");
            all += $"word{i} ";
            if (i % 7 == 0)
                Take();
        }
        Take();
        Assert.True(text.Length <= SessionFeed.MaxLiveLength);
        Assert.EndsWith(text, all);

        SessionFeed.Publish(Messages(2), Session);
        Take();
        Assert.Equal(("", ""), (kind, text));
    }

    [Fact]
    public void EditorContextAddedForTheModelIsNotShown()
    {
        SessionFeed.Publish([new ChatMessage("user", "Explain this\n\n<editor_context source=\"vscode\">\nOpen file: a.cs\n</editor_context>")], Session);
        var item = Assert.Single(new SessionFeed.Cursor().TakeUpdates().SelectMany(update => update.Items ?? []));
        Assert.Equal("Explain this", item.Text);
    }

    [Fact]
    public void NothingIsRecordedWithoutAHub()
    {
        SessionFeed.Reset();
        SessionFeed.Publish(Messages(3), Session);
        SessionFeed.Thinking("hm");
        SessionFeed.Enable();
        Assert.DoesNotContain(new SessionFeed.Cursor().TakeUpdates(), update => update.Items?.Count > 0 || update.Live?.Text.Length > 0);
    }

    [Theory]
    [InlineData("/model gpt", false)]
    [InlineData("/quit", false)]
    [InlineData("/goalkeeper", false)]
    [InlineData("/goal tests pass", true)]
    [InlineData("/clear", true)]
    [InlineData("hello", true)]
    public void OnlySomeSlashCommandsAreAccepted(string text, bool accepted)
    {
        SessionFeed.SetWaiting();
        RemoteControl.Receive(new HubCommand(HubCommand.Message, text));
        Assert.Equal(accepted, RemoteControl.TryTakeInput(out _));
    }

    [Fact]
    public void EscapeSequencesDoNotReachTheTerminal()
    {
        SessionFeed.SetWaiting();
        RemoteControl.Receive(new HubCommand(HubCommand.Message, "a\u001b[2Jb\r\nc"));
        Assert.True(RemoteControl.TryTakeInput(out var text));
        Assert.Equal("a[2Jb\nc", text);
    }

    [Fact]
    public void StoppingATurnThatIsOverDoesNotStopTheNext()
    {
        RemoteControl.Receive(new HubCommand(HubCommand.Cancel));
        SessionFeed.SetWaiting();
        Assert.False(RemoteControl.TryTakeInput(out _));
        SessionFeed.SetWorking();
        Assert.False(RemoteControl.TryTakeTurnCommand(out _));
    }

    [Theory]
    [InlineData("other", "Allow once")]
    [InlineData("q", "Allow always")]
    public void WrongAnswersToAnApprovalAreIgnored(string id, string choice)
    {
        var question = new HubApproval("q", "Allow?", "", [], ["Allow once", "Deny"]);
        var answer = RemoteControl.Ask(question, cancellationToken =>
        {
            RemoteControl.Receive(new HubCommand(HubCommand.Approve, ApprovalId: id, Choice: choice));
            cancellationToken.ThrowIfCancellationRequested();
            return "from the terminal";
        });
        Assert.Equal("from the terminal", answer);
    }

    [Theory]
    [InlineData(HubCommand.Cancel, null)]
    [InlineData(HubCommand.Message, "do something else")]
    public void InterruptingDeniesAnOpenApproval(string type, string? text)
    {
        var question = new HubApproval("q", "Allow?", "", [], ["Allow once", "Deny"]);
        var answer = RemoteControl.Ask(question, cancellationToken =>
        {
            RemoteControl.Receive(new HubCommand(type, text));
            cancellationToken.ThrowIfCancellationRequested();
            return "from the terminal";
        });
        Assert.Equal("Deny", answer);
        Assert.True(RemoteControl.TryTakeTurnCommand(out var command));
        Assert.Equal(type, command.Type);
    }

    [Fact]
    public async Task RunningTurnIsSteeredFromTheHub()
    {
        // Without a terminal the turn's keyboard watcher cannot run.
        if (Console.IsInputRedirected)
            return;

        RemoteControl.Receive(new HubCommand(HubCommand.Message, "use the other file"));
        var steering = await Assert.ThrowsAsync<ChatControls.SteeringCommentException>(() =>
            ChatControls.RunWithChatControls<int>(async (cancellationToken, _) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
                return 0;
            }));
        Assert.Equal("use the other file", steering.Comment);
    }

    [Theory]
    [InlineData("192.168.1.5", "https://192.168.1.5:7430")]
    [InlineData("nas:9000", "https://nas:9000")]
    [InlineData("nas:443", "https://nas")]
    [InlineData("https://nas.example/", "https://nas.example")]
    [InlineData("http://nas", null)]
    [InlineData("", null)]
    public void AddressesAreCompleted(string address, string? expected) =>
        Assert.Equal(expected, HubClient.ParseAddress(address));

    [Fact]
    public void ServiceDefinitionsQuoteTheirArguments()
    {
        string[] command = ["/home/a b/sif", "--name", "50% \"$HOME\""];
        var unit = HubService.BuildSystemdUnit(command, "/opt/dotnet");
        Assert.Contains("ExecStart=\"/home/a b/sif\" \"--name\" \"50%% \\\"$$HOME\\\"\"\n", unit.ReplaceLineEndings("\n"));
        Assert.Contains("<string>50% &quot;$HOME&quot;</string>", HubService.BuildLaunchdPlist(command, "/opt/dotnet", "/tmp/log"));
    }
}
