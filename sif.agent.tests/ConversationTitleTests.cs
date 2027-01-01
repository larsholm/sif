using System.Text.Json.Nodes;
using sif.agent.Services;
using Spectre.Console;
using Xunit;

namespace sif.agent.tests;

public sealed class ConversationTitleTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sif-titles-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void TitleIsSavedAndSurvivesResumeAndCompactionUntilHistoryIsCleared()
    {
        var store = ConversationStore.Create(_root, null);
        store.Save([
            new ChatMessage("system", "System configuration"),
            new ChatMessage("user", "  Fix\t the login\r\npage  "),
            new ChatMessage("assistant", "Investigating")
        ]);

        Assert.Equal("Fix the login page", Assert.Single(ConversationStore.List(_root)).Title);
        Assert.True(ConversationStore.TryOpen(_root, store.Session.Id, out var reopened, out _, out var error), error);
        reopened!.Save([
            new ChatMessage("system", "Compacted conversation summary"),
            new ChatMessage("user", "Now add tests")
        ]);
        Assert.Equal("Fix the login page", Assert.Single(ConversationStore.List(_root)).Title);

        reopened.Save([new ChatMessage("system", "System configuration")]);
        Assert.Null(reopened.Session.Title);
        reopened.Save([new ChatMessage("user", "Build a dashboard")]);
        Assert.Equal("Build a dashboard", Assert.Single(ConversationStore.List(_root)).Title);
    }

    [Fact]
    public void LegacyChatTitleUsesPreviewWithoutReadingHistory()
    {
        var store = ConversationStore.Create(_root, null);
        store.Save([new ChatMessage("user", "Fix the old project")]);
        var metadataPath = Path.Combine(_root, store.Session.Id, "session.json");
        var metadata = JsonNode.Parse(File.ReadAllText(metadataPath))!.AsObject();
        metadata.Remove("Title");
        File.WriteAllText(metadataPath, metadata.ToJsonString());
        File.Delete(Path.Combine(_root, store.Session.Id, "history.json"));

        var session = Assert.Single(ConversationStore.List(_root));
        Assert.Equal("Fix the old project", session.DisplayTitle);
        Assert.Contains("Fix the old project", ResumePicker.FormatConfirmation(session));
        Assert.Contains("Fix the old project", ResumePicker.FormatChoice(session));
    }

    [Fact]
    public void ResumePromptsEscapeTitlesAndIncludeSessionDetails()
    {
        var store = ConversationStore.Create(_root, null);
        store.Save([new ChatMessage("user", "Fix [red] markup")]);

        var confirmation = ResumePicker.FormatConfirmation(store.Session);
        var choice = ResumePicker.FormatChoice(store.Session);
        foreach (var markup in new[] { confirmation, choice })
        {
            Assert.Contains("[bold]Fix [[red]] markup[/]", markup);
            Assert.Contains("1 messages", markup);
            Assert.Contains("Fix [red] markup", Markup.Remove(markup));
        }
        Assert.Contains(store.Session.UpdatedAt, confirmation);
        Assert.Contains(store.Session.Id, choice);
    }

    [Fact]
    public void ResumePromptsShowTheModelThatLastAnswered()
    {
        var store = ConversationStore.Create(_root, "first-model");
        store.Save([new ChatMessage("user", "Compare models")], "org/second[q5]");
        store.Save([new ChatMessage("user", "Compare models"), new ChatMessage("assistant", "Done")]);

        var session = Assert.Single(ConversationStore.List(_root));
        Assert.Equal("org/second[q5]", session.Model);
        Assert.Contains("org/second[q5]", Markup.Remove(ResumePicker.FormatConfirmation(session)));
        Assert.Contains("org/second[q5]", Markup.Remove(ResumePicker.FormatChoice(session)));
    }

    [Fact]
    public void ResumePromptsShowTheFolder()
    {
        var store = ConversationStore.Create(_root, null, Path.Combine(_root, "lab[qwen]"));
        store.Save([new ChatMessage("user", "Build the lab")]);

        Assert.Contains("lab[qwen]", Markup.Remove(ResumePicker.FormatConfirmation(store.Session)));
        Assert.Contains("lab[qwen]", Markup.Remove(ResumePicker.FormatChoice(store.Session)));
        Assert.DoesNotContain(_root, Markup.Remove(ResumePicker.FormatChoice(store.Session)));

        var legacy = store.Session with { WorkingDirectory = null };
        Assert.Contains("Build the lab[/] from", ResumePicker.FormatConfirmation(legacy));
    }

    [Fact]
    public void StartingNewChatKeepsThePreviousOneResumable()
    {
        var contextSession = ContextStore.GetSessionId();
        try
        {
            var previous = ConversationStore.Create(_root, "first-model");
            previous.Save([new ChatMessage("user", "Long task"), new ChatMessage("assistant", "Progress")]);
            var goal = new ConversationGoal("Tests pass.", DateTimeOffset.UtcNow.ToString("O"));
            previous.SetGoal(goal);

            var next = previous.StartNew("second-model");
            next.Save([new ChatMessage("system", "System configuration")]);

            Assert.NotEqual(previous.Session.Id, next.Session.Id);
            Assert.NotEqual(previous.Session.ContextSessionId, next.Session.ContextSessionId);
            Assert.Equal(next.Session.ContextSessionId, ContextStore.GetSessionId());
            Assert.Equal("second-model", next.Session.Model);
            Assert.Null(next.Session.Goal);

            Assert.True(ConversationStore.TryOpen(_root, previous.Session.Id, out var reopened, out var history, out var error), error);
            Assert.Equal(2, history!.Count);
            Assert.Equal(goal, reopened!.Session.Goal);
            Assert.Equal("first-model", reopened.Session.Model);
            Assert.Equal(previous.Session.ContextSessionId, ContextStore.GetSessionId());
        }
        finally
        {
            ContextStore.UseSession(contextSession);
        }
    }

    [Theory]
    [InlineData(null, "Untitled chat")]
    [InlineData(" \t\n", "Untitled chat")]
    [InlineData("Short title", "Short title")]
    [InlineData("Please fix the login page and add regression coverage for all browsers", "Please fix the login page and add regression coverage for...")]
    public void TitleIsShortAndReadable(string? message, string expected)
    {
        Assert.Equal(expected, ConversationStore.MakeTitle(message));
    }

    [Fact]
    public void LongWordTitleIsBoundedWithoutSplittingSurrogatePairs()
    {
        var title = ConversationStore.MakeTitle(new string('a', 56) + "😀" + new string('b', 20));
        Assert.Equal(new string('a', 56) + "...", title);
        Assert.True(title.Length <= 60);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
