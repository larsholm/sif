using Spectre.Console;
using sif.agent.Services;
using sif.hub;

namespace sif.agent;

/// <summary>
/// What the user does from the hub: messages, stopping a turn, and answers to approval
/// questions. The prompt and the turn controls take these next to the keyboard's input.
/// </summary>
internal static class RemoteControl
{
    // Other commands print to the terminal or open a menu there, which would leave the
    // session waiting for someone at the keyboard.
    private static readonly string[] AllowedSlashCommands = ["/goal", "/clear", "/compact"];

    private static readonly List<HubCommand> Queue = [];
    private static readonly Lock Sync = new();
    private static PendingApproval? _approval;

    private sealed record PendingApproval(HubApproval Question, CancellationTokenSource Answered)
    {
        public string? Choice { get; set; }
    }

    public static void Receive(HubCommand command)
    {
        switch (command.Type)
        {
            case HubCommand.Approve:
                lock (Sync)
                {
                    if (_approval is { } approval && approval.Question.Id == command.ApprovalId &&
                        command.Choice is { } choice && approval.Question.Choices.Contains(choice))
                        Answer(approval, choice);
                }
                break;

            case HubCommand.Cancel when SessionFeed.IsWorking:
                Enqueue(command, interrupts: true);
                break;

            case HubCommand.Message:
                var text = Clean(command.Text ?? "");
                if (text.Length is 0 or > HubProtocol.MaxCommandLength)
                    break;

                if (text.StartsWith('/'))
                {
                    var name = text.Split((char[]?)null, 2)[0];
                    if (!AllowedSlashCommands.Contains(name, StringComparer.Ordinal))
                    {
                        SessionFeed.SetNotice($"{name} only works in the terminal. From here you can use {string.Join(", ", AllowedSlashCommands)}.");
                        break;
                    }

                    if (SessionFeed.IsWorking)
                    {
                        SessionFeed.SetNotice($"{name} works once the agent is waiting for you. Stop it first, or try again later.");
                        break;
                    }
                }

                SessionFeed.SetNotice(null);
                Enqueue(command with { Text = text }, interrupts: command.Queue != true && SessionFeed.IsWorking);
                break;
        }
    }

    private static void Enqueue(HubCommand command, bool interrupts)
    {
        lock (Sync)
        {
            Queue.Add(command);

            // The turn cannot stop while it waits for an answer.
            if (interrupts && _approval is { } approval)
                Answer(approval, "Deny");
        }
    }

    private static void Answer(PendingApproval approval, string choice)
    {
        if (approval.Choice is not null)
            return;

        approval.Choice = choice;
        approval.Answered.Cancel();
    }

    /// <summary>The next message for the prompt. Requests to stop a turn that is over are dropped.</summary>
    public static bool TryTakeInput(out string text)
    {
        lock (Sync)
        {
            Queue.RemoveAll(command => command.Type == HubCommand.Cancel);
            var command = Queue.FirstOrDefault();
            if (command is not null)
                Queue.RemoveAt(0);
            text = command?.Text ?? "";
            return command is not null;
        }
    }

    /// <summary>The next command for a running turn. Slash commands wait for the prompt.</summary>
    public static bool TryTakeTurnCommand(out HubCommand command) =>
        TryTake(candidate => candidate.Text?.StartsWith('/') != true, out command);

    public static bool TryTakeCancel() => TryTake(command => command.Type == HubCommand.Cancel, out _);

    private static bool TryTake(Predicate<HubCommand> match, out HubCommand command)
    {
        lock (Sync)
        {
            var index = Queue.FindIndex(match);
            command = index >= 0 ? Queue[index] : null!;
            if (index >= 0)
                Queue.RemoveAt(index);
            return index >= 0;
        }
    }

    /// <summary>
    /// Asks in the terminal and on the hub, and returns the first answer.
    /// <paramref name="terminalOnly"/> lists choices that the hub does not offer.
    /// </summary>
    public static string Ask(string title, string detail, IReadOnlyList<string> warnings, IReadOnlyList<string> choices, params string[] terminalOnly)
    {
        var prompt = new SelectionPrompt<string>().Title(title).AddChoices(choices);
        return Ask(
            new HubApproval(Guid.NewGuid().ToString("N"), title, detail, warnings, choices.Except(terminalOnly).ToArray()),
            cancellationToken => InteractivePrompt.Run(() => prompt.ShowAsync(AnsiConsole.Console, cancellationToken).GetAwaiter().GetResult()));
    }

    internal static string Ask(HubApproval question, Func<CancellationToken, string> askInTerminal)
    {
        using var answered = new CancellationTokenSource();
        var approval = new PendingApproval(question, answered);
        lock (Sync)
            _approval = approval;
        SessionFeed.SetApproval(question);
        try
        {
            return askInTerminal(answered.Token);
        }
        catch (OperationCanceledException) when (approval.Choice is not null)
        {
            // The prompt hides the cursor and does not get to show it again. Without a console there is none to show.
            if (!Console.IsOutputRedirected)
                AnsiConsole.Cursor.Show();
            AnsiConsole.MarkupLine($"\n[dim]Answered from the hub:[/] {approval.Choice.EscapeMarkup()}");
            return approval.Choice;
        }
        finally
        {
            lock (Sync)
                _approval = null;
            SessionFeed.SetApproval(null);
        }
    }

    // The text is echoed in the terminal, where escape sequences would take effect.
    private static string Clean(string text) =>
        new string(text.ReplaceLineEndings("\n").Where(c => c == '\n' || !char.IsControl(c)).ToArray()).Trim();

    internal static void Reset()
    {
        lock (Sync)
        {
            Queue.Clear();
            _approval = null;
        }
    }
}
