using sif.agent;
using Xunit;

namespace sif.agent.tests;

public sealed class ChatInputReaderTests
{
    [Fact]
    public void SuggestsCommandsMatchingWhatWasTyped()
    {
        var suggestions = ChatInputReader.ComputeSlashSuggestions("/co");

        Assert.Equal(["/compact", "/context"], suggestions.Select(s => s.Display));
        Assert.Equal("/context ", suggestions[1].Insert); // Commands that take arguments leave room for them.
        Assert.Equal("/compact", suggestions[0].Insert);
    }

    [Fact]
    public void SuggestsSubcommandsAfterASpace()
    {
        var suggestions = ChatInputReader.ComputeSlashSuggestions("/context se");

        var suggestion = Assert.Single(suggestions);
        Assert.Equal("/context search", suggestion.Display);
        Assert.Equal("/context search ", suggestion.Insert);
    }

    [Theory]
    [InlineData("")]
    [InlineData("hello")]
    [InlineData("/zzz")]
    [InlineData("/sys be brief")]
    [InlineData("/context\nmore")]
    public void SuggestsNothingOutsideKnownCommands(string text)
    {
        Assert.Empty(ChatInputReader.ComputeSlashSuggestions(text));
    }

    [Fact]
    public void MatchesCaseInsensitively()
    {
        Assert.Contains(ChatInputReader.ComputeSlashSuggestions("/HE"), s => s.Display == "/help");
    }
}
