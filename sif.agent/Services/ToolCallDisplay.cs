using System.Text;
using System.Text.Json;
using Spectre.Console;

namespace sif.agent.Services;

/// <summary>
/// Describes a tool call to the user before it runs: the command, the file and
/// range, or the change being made, rather than the raw JSON arguments.
/// </summary>
internal static class ToolCallDisplay
{
    internal const int MaxCommandLines = 20;
    internal const int MaxTextLines = 10;
    private const int MaxLineLength = 400;
    private const int MaxValueLength = 200;

    /// <summary>
    /// Markup for the call. The first line follows the tool name; the rest are indented below it.
    /// </summary>
    public static string ToMarkup(string prefix, string toolName, string argumentsJson)
    {
        var lines = Describe(toolName, argumentsJson);
        var sb = new StringBuilder();
        sb.Append("[dim]").Append(prefix.EscapeMarkup()).Append(Clean(toolName).EscapeMarkup());
        if (lines[0].Text.Length > 0)
            sb.Append(' ').Append(lines[0].Text.EscapeMarkup());
        sb.Append("[/]");

        foreach (var line in lines.Skip(1))
        {
            var style = line.Kind switch
            {
                ToolCallLineKind.Removed => "red dim",
                ToolCallLineKind.Added => "green dim",
                _ => "dim"
            };
            sb.Append($"\n[{style}]    ").Append(line.Text.EscapeMarkup()).Append("[/]");
        }

        return sb.ToString();
    }

    /// <summary>Always returns at least one line, which is empty for a call without arguments.</summary>
    internal static IReadOnlyList<ToolCallLine> Describe(string toolName, string argumentsJson)
    {
        if (!JsonArgs.TryParseObject(argumentsJson, out var document, out _))
            return [new(Shorten(argumentsJson, MaxValueLength))];

        using (document)
        {
            var root = document.RootElement;
            return toolName switch
            {
                "bash" when JsonArgs.TryString(root, out var command, ToolArgumentNames.Command) => DescribeBash(root, command),
                "read" when JsonArgs.TryString(root, out var path, ToolArgumentNames.Path) => DescribeRead(root, path),
                "edit" when JsonArgs.TryString(root, out var path, ToolArgumentNames.Path) => DescribeEdit(root, path),
                "write" when JsonArgs.TryString(root, out var path, ToolArgumentNames.Path) => DescribeWrite(root, path),
                _ => [new(DescribeArguments(root))]
            };
        }
    }

    private static List<ToolCallLine> DescribeBash(JsonElement root, string command)
    {
        var commandLines = SplitLines(command.Trim());
        var timeout = JsonArgs.Double(root, 0, ToolArgumentNames.Timeout);
        var suffix = timeout > 0 ? $" (timeout {timeout:0.##}s)" : "";
        if (commandLines.Length == 1)
            return [new(Shorten(commandLines[0], MaxLineLength) + suffix)];

        var lines = new List<ToolCallLine> { new(suffix.TrimStart()) };
        AddText(lines, commandLines, ToolCallLineKind.Plain, "", MaxCommandLines);
        return lines;
    }

    private static List<ToolCallLine> DescribeRead(JsonElement root, string path)
    {
        var skip = Math.Max(0, JsonArgs.Int(root, 0, ToolArgumentNames.SkipLines));
        var limit = JsonArgs.Int(root, 0, ToolArgumentNames.LineLimit);
        var range = (skip, limit) switch
        {
            ( > 0, > 0) => $" (lines {skip + 1L}-{(long)skip + limit})",
            ( > 0, _) => $" (from line {skip + 1L})",
            (_, > 0) => $" (first {limit} lines)",
            _ => ""
        };
        return [new(Shorten(path, MaxLineLength) + range)];
    }

    private static List<ToolCallLine> DescribeEdit(JsonElement root, string path)
    {
        var oldLines = SplitLines(JsonArgs.String(root, "", ToolArgumentNames.OldText));
        var newLines = SplitLines(JsonArgs.String(root, "", ToolArgumentNames.NewText));

        // Models include unchanged lines around an edit to make it unique.
        // Leave those out so that the limit is spent on what changes.
        var start = 0;
        while (start < oldLines.Length && start < newLines.Length && oldLines[start] == newLines[start])
            start++;
        var end = 0;
        while (end < oldLines.Length - start && end < newLines.Length - start && oldLines[^(end + 1)] == newLines[^(end + 1)])
            end++;

        var suffix = JsonArgs.Bool(root, false, ToolArgumentNames.ReplaceAll) ? " (replace all)" : "";
        var lines = new List<ToolCallLine> { new(Shorten(path, MaxLineLength) + suffix) };
        AddText(lines, oldLines[start..^end], ToolCallLineKind.Removed, "- ", MaxTextLines);
        AddText(lines, newLines[start..^end], ToolCallLineKind.Added, "+ ", MaxTextLines);
        return lines;
    }

    private static List<ToolCallLine> DescribeWrite(JsonElement root, string path)
    {
        var content = JsonArgs.String(root, "", ToolArgumentNames.Content);
        var contentLines = SplitLines(content);
        if (contentLines is [.., ""])
            contentLines = contentLines[..^1];

        var count = contentLines.Length == 1 ? "1 line" : $"{contentLines.Length:N0} lines";
        var lines = new List<ToolCallLine> { new($"{Shorten(path, MaxLineLength)} ({count}, {content.Length:N0} chars)") };
        AddText(lines, contentLines, ToolCallLineKind.Added, "+ ", MaxTextLines);
        return lines;
    }

    private static string DescribeArguments(JsonElement root) =>
        string.Join(", ", root.EnumerateObject().Select(property =>
        {
            var value = property.Value.ValueKind == JsonValueKind.String
                ? property.Value.GetString() ?? ""
                : property.Value.GetRawText();
            return $"{Clean(property.Name)}: {Shorten(value, MaxValueLength)}";
        }));

    private static void AddText(List<ToolCallLine> lines, string[] text, ToolCallLineKind kind, string prefix, int maxLines)
    {
        // Showing the last line takes no more room than saying that it was left out.
        var shown = text.Length <= maxLines + 1 ? text.Length : maxLines;
        foreach (var line in text.Take(shown))
            lines.Add(new(prefix + Shorten(line, MaxLineLength), kind));
        if (shown < text.Length)
            lines.Add(new($"... ({text.Length - shown:N0} more lines)"));
    }

    private static string[] SplitLines(string text) =>
        text.Length == 0 ? [] : text.ReplaceLineEndings("\n").Split('\n');

    private static string Shorten(string text, int maxLength)
    {
        if (text.Length <= maxLength)
            return Clean(text);

        // Do not cut a surrogate pair in half.
        var length = char.IsHighSurrogate(text[maxLength - 1]) ? maxLength - 1 : maxLength;
        return $"{Clean(text[..length])}... ({text.Length - length:N0} more chars)";
    }

    /// <summary>
    /// Keeps text on one line and makes control characters visible, so that an escape
    /// sequence in an argument cannot change what the terminal shows of the call.
    /// </summary>
    private static string Clean(string text)
    {
        if (!text.Any(char.IsControl))
            return text;

        var sb = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            sb.Append(c switch
            {
                '\t' => "    ",
                '\n' => "\\n",
                '\r' => "\\r",
                _ when char.IsControl(c) => $"\\x{(int)c:x2}",
                _ => c.ToString()
            });
        }
        return sb.ToString();
    }
}

internal enum ToolCallLineKind
{
    Plain,
    Removed,
    Added
}

internal sealed record ToolCallLine(string Text, ToolCallLineKind Kind = ToolCallLineKind.Plain);
