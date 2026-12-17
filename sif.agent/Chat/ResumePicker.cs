using Spectre.Console;
using sif.agent.Services;

namespace sif.agent;

/// <summary>Lists saved conversations for <c>/resume</c> and formats them for display.</summary>
internal static class ResumePicker
{
    internal static string? Select()
    {
        // ConversationStore.List reads only compact session metadata. The message
        // payload is loaded later, only for the selected /resume <id> command.
        var sessions = ConversationStore.List();
        if (sessions.Count == 0)
        {
            AnsiConsole.MarkupLine("[dim]No saved conversations yet.[/]\n");
            return null;
        }

        var choices = sessions
            .Select(session => new ResumeChoice(session, FormatChoice(session)))
            .Append(new ResumeChoice(null, "[dim]Cancel[/]"))
            .ToList();
        var selected = AnsiConsole.Prompt(
            new SelectionPrompt<ResumeChoice>()
                .Title("[green]Choose a saved conversation[/] [dim](↑/↓ then Enter)[/]")
                .PageSize(Math.Min(12, choices.Count))
                .UseConverter(choice => choice.Label)
                .AddChoices(choices));

        return selected.Session?.Id;
    }

    internal static string FormatConfirmation(ConversationSession session)
        => $"[yellow]An unfinished chat [bold]{session.DisplayTitle.EscapeMarkup()}[/] from {session.UpdatedAt.EscapeMarkup()} ({session.MessageCount:N0} messages) was found. Resume it?[/]";

    internal static string FormatChoice(ConversationSession session)
    {
        var updatedAt = DateTimeOffset.TryParse(session.UpdatedAt, out var timestamp)
            ? timestamp.ToString("yyyy-MM-dd HH:mm") + " UTC"
            : session.UpdatedAt;
        var state = session.Status.Equals("active", StringComparison.OrdinalIgnoreCase)
            ? "[yellow]unfinished[/]"
            : "[dim]closed[/]";
        return $"[bold]{session.DisplayTitle.EscapeMarkup()}[/]  {state}  [dim]{updatedAt.EscapeMarkup()} · {session.MessageCount:N0} messages · {session.Id.EscapeMarkup()}[/]";
    }

    private sealed record ResumeChoice(ConversationSession? Session, string Label);
}
