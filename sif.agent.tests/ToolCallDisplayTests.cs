using System.Text.Json;
using sif.agent.Services;
using Spectre.Console;
using Xunit;

namespace sif.agent.tests;

public sealed class ToolCallDisplayTests
{
    [Theory]
    [InlineData("bash", """{"command":"dotnet test"}""", "dotnet test")]
    [InlineData("bash", """{"cmd":"dotnet test","timeout":120}""", "dotnet test (timeout 120s)")]
    [InlineData("read", """{"path":"a.cs"}""", "a.cs")]
    [InlineData("read", """{"path":"a.cs","limit":50}""", "a.cs (first 50 lines)")]
    [InlineData("read", """{"path":"a.cs","skiplines":100}""", "a.cs (from line 101)")]
    [InlineData("read", """{"file_path":"a.cs","skiplines":100,"limit":50}""", "a.cs (lines 101-150)")]
    [InlineData("ctx_search", """{"query":"error","limit":8}""", "query: error, limit: 8")]
    [InlineData("mcp_tool", """{"items":["a","b"],"nested":{"x":1}}""", """items: ["a","b"], nested: {"x":1}""")]
    [InlineData("bash", """{"timeout":5}""", "timeout: 5")]
    [InlineData("ctx_stats", "{}", "")]
    public void DescribesCallOnOneLine(string tool, string arguments, string expected)
    {
        Assert.Equal(expected, Assert.Single(ToolCallDisplay.Describe(tool, arguments)).Text);
    }

    [Fact]
    public void EditShowsOnlyTheLinesThatChange()
    {
        var lines = Describe("edit", new { path = "a.cs", oldText = "same\nold\nend", newText = "same\nnew\nextra\nend", replaceAll = true });

        Assert.Equal(["a.cs (replace all)", "- old", "+ new", "+ extra"], lines.Select(line => line.Text));
        Assert.Equal(
            [ToolCallLineKind.Plain, ToolCallLineKind.Removed, ToolCallLineKind.Added, ToolCallLineKind.Added],
            lines.Select(line => line.Kind));
    }

    [Fact]
    public void EditThatRepeatsALineShowsTheAddedLine()
    {
        var lines = Describe("edit", new { path = "a.cs", oldText = "a", newText = "a\na" });

        Assert.Equal(["a.cs", "+ a"], lines.Select(line => line.Text));
    }

    [Fact]
    public void WriteShowsSizeAndStartOfContent()
    {
        var content = string.Concat(Enumerable.Range(1, 30).Select(i => $"line {i}\n"));

        var lines = Describe("write", new { path = "a.txt", content });

        Assert.Equal($"a.txt (30 lines, {content.Length} chars)", lines[0].Text);
        Assert.Equal("+ line 1", lines[1].Text);
        Assert.Equal("... (20 more lines)", lines[^1].Text);
        Assert.Equal(ToolCallDisplay.MaxTextLines + 2, lines.Count);
    }

    [Fact]
    public void MultilineCommandIsShownBelowTheToolName()
    {
        var lines = Describe("bash", new { command = "cd src\r\nmake", timeout = 60 });

        Assert.Equal(["(timeout 60s)", "cd src", "make"], lines.Select(line => line.Text));
    }

    [Fact]
    public void LongValuesAreShortened()
    {
        var line = Assert.Single(Describe("mcp_tool", new { text = new string('x', 1000) }));

        Assert.EndsWith("... (800 more chars)", line.Text);
    }

    [Fact]
    public void ControlCharactersAreMadeVisible()
    {
        var line = Assert.Single(Describe("bash", new { command = "echo a\u001b[2K\rb" }).Take(1));

        Assert.DoesNotContain(line.Text, char.IsControl);
    }

    [Fact]
    public void MarkupInArgumentsIsShownLiterally()
    {
        var arguments = JsonSerializer.Serialize(new { path = "a[0].cs", oldText = "x[1]", newText = "[red]y[/]" });

        var text = Markup.Remove(ToolCallDisplay.ToMarkup("→ ", "edit", arguments));

        Assert.Equal("→ edit a[0].cs\n    - x[1]\n    + [red]y[/]", text);
    }

    private static IReadOnlyList<ToolCallLine> Describe(string tool, object arguments) =>
        ToolCallDisplay.Describe(tool, JsonSerializer.Serialize(arguments));
}
