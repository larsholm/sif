using System.Text;
using Spectre.Console;
using sif.agent.Services;
using sif.hub;

namespace sif.agent;

/// <summary>
/// Keyboard controls while the agent works: Escape cancels the turn, and typed text
/// becomes a steering comment that interrupts the turn or waits for the next tool call.
/// </summary>
internal static class ChatControls
{
    private static bool _steeringPromptShown;

    /// <summary>
    /// Held while a steering prompt opens or the live token counter redraws its line,
    /// so the counter cannot erase a comment that is being typed.
    /// </summary>
    internal static object TerminalLineLock { get; } = new();

    /// <summary>True while a steering comment is being typed.</summary>
    internal static bool IsSteeringPromptShown => Volatile.Read(ref _steeringPromptShown);

    internal static async Task<T> RunWithEscapeCancel<T>(Func<CancellationToken, Task<T>> action)
    {
        using var cts = new CancellationTokenSource();
        var actionTask = action(cts.Token);
        var escapeTask = WatchEscapeForCancelAsync(cts);

        try
        {
            var completed = await Task.WhenAny(actionTask, escapeTask);
            if (completed == escapeTask && cts.IsCancellationRequested)
                throw new OperationCanceledException(cts.Token);

            return await actionTask;
        }
        finally
        {
            cts.Cancel();
            try { await escapeTask; } catch { }
        }
    }

    /// <summary>
    /// Runs a chat turn while accepting Escape cancellation and a <c>btw</c>
    /// steering comment from the terminal.
    /// </summary>
    internal static async Task<(T Result, IReadOnlyList<string> PendingComments)> RunWithChatControls<T>(Func<CancellationToken, SteeringMailbox, Task<T>> action)
    {
        using var cts = new CancellationTokenSource();
        var mailbox = new SteeringMailbox();
        var actionTask = action(cts.Token, mailbox);
        var controlTask = WatchChatControlsAsync(cts, mailbox);

        try
        {
            var completed = await Task.WhenAny(actionTask, controlTask);
            if (completed == controlTask)
            {
                var comment = await controlTask;
                if (!string.IsNullOrEmpty(comment))
                {
                    // Do not start the resumed turn until the cancelled one has
                    // fully stopped mutating history or writing to the terminal.
                    try { await actionTask; } catch { }
                    throw new SteeringCommentException(comment);
                }

                throw new OperationCanceledException(cts.Token);
            }

            var result = await actionTask;
            // Stop the console watcher before draining its queue, so a comment
            // typed as the turn finishes cannot be stranded in the mailbox.
            cts.Cancel();
            try { await controlTask; } catch { }
            return (result, mailbox.TakeAll());
        }
        finally
        {
            cts.Cancel();
            try { await controlTask; } catch { }
        }
    }

    internal static string FormatSteeringComments(IReadOnlyList<string> comments)
    {
        return comments.Count == 1
            ? $"User steering comment: {comments[0]}"
            : "User steering comments:\n" + string.Join("\n", comments.Select(comment => $"- {comment}"));
    }

    private static async Task WatchEscapeForCancelAsync(CancellationTokenSource cts)
    {
        while (!cts.IsCancellationRequested)
        {
            try
            {
                if (!InteractivePrompt.IsActive && RemoteControl.TryTakeCancel())
                {
                    AnsiConsole.MarkupLine("\n[dim]Cancelled from the hub...[/]");
                    cts.Cancel();
                    return;
                }

                if (!InteractivePrompt.IsActive && Console.KeyAvailable)
                {
                    var key = Console.ReadKey(intercept: true);
                    if (key.Key == ConsoleKey.Escape)
                    {
                        AnsiConsole.MarkupLine("\n[dim]Cancelling...[/]");
                        cts.Cancel();
                        return;
                    }
                }
            }
            catch (InvalidOperationException)
            {
                return;
            }

            try
            {
                await Task.Delay(25, cts.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private static async Task<string?> WatchChatControlsAsync(CancellationTokenSource cts, SteeringMailbox mailbox)
    {
        try
        {
            return await ReadChatControlsAsync(cts, mailbox);
        }
        finally
        {
            Volatile.Write(ref _steeringPromptShown, false);
        }
    }

    private static async Task<string?> ReadChatControlsAsync(CancellationTokenSource cts, SteeringMailbox mailbox)
    {
        var input = new StringBuilder();

        while (!cts.IsCancellationRequested)
        {
            try
            {
                if (!InteractivePrompt.IsActive && RemoteControl.TryTakeTurnCommand(out var command))
                {
                    if (command.Type == HubCommand.Cancel)
                    {
                        AnsiConsole.MarkupLine("\n[dim]Cancelled from the hub...[/]");
                        cts.Cancel();
                        return null;
                    }

                    if (SteeringComment.TryParse(command.Text ?? "", out var remoteComment, out var defer))
                    {
                        AnsiConsole.MarkupLine($"\n[blue]steer>[/] {remoteComment.EscapeMarkup()} [dim](from the hub)[/]");
                        if (!defer && command.Queue != true)
                        {
                            cts.Cancel();
                            return remoteComment;
                        }

                        mailbox.Enqueue(remoteComment);
                    }
                }

                if (!InteractivePrompt.IsActive && Console.KeyAvailable)
                {
                    var key = Console.ReadKey(intercept: true);
                    if (key.Key == ConsoleKey.Escape)
                    {
                        AnsiConsole.MarkupLine("\n[dim]Cancelling...[/]");
                        cts.Cancel();
                        return null;
                    }

                    if (key.Key == ConsoleKey.Enter)
                    {
                        var submittedInput = input.ToString();
                        if (string.IsNullOrWhiteSpace(submittedInput))
                        {
                            if (IsSteeringPromptShown)
                            {
                                Console.WriteLine();
                                input.Clear();
                                Volatile.Write(ref _steeringPromptShown, false);
                            }

                            continue;
                        }

                        Console.WriteLine();
                        if (SteeringComment.TryParse(submittedInput, out var comment, out var deferUntilToolCall))
                        {
                            if (deferUntilToolCall)
                            {
                                mailbox.Enqueue(comment);
                                AnsiConsole.MarkupLine("[dim]Steering comment queued for the next tool call.[/]");
                                input.Clear();
                                Volatile.Write(ref _steeringPromptShown, false);
                                continue;
                            }

                            cts.Cancel();
                            return comment;
                        }

                        AnsiConsole.MarkupLine("[yellow]Enter a steering comment, or Escape to cancel.[/]");
                        input.Clear();
                        Volatile.Write(ref _steeringPromptShown, false);
                        continue;
                    }

                    if (key.Key == ConsoleKey.Backspace)
                    {
                        if (input.Length > 0)
                        {
                            input.Length--;
                            Console.Write("\b \b");
                        }
                        continue;
                    }

                    if (!char.IsControl(key.KeyChar))
                    {
                        if (!IsSteeringPromptShown)
                        {
                            lock (TerminalLineLock)
                            {
                                Volatile.Write(ref _steeringPromptShown, true);
                                AnsiConsole.Write(new Markup("\n[blue]steer>[/] "));
                            }
                        }

                        input.Append(key.KeyChar);
                        Console.Write(key.KeyChar);
                    }
                }
            }
            catch (InvalidOperationException)
            {
                return null;
            }

            try
            {
                await Task.Delay(25, cts.Token);
            }
            catch (OperationCanceledException)
            {
                return null;
            }
        }

        return null;
    }

    internal sealed class SteeringCommentException : OperationCanceledException
    {
        public string Comment { get; }

        public SteeringCommentException(string comment)
            : base("Agent turn was steered by the user.")
        {
            Comment = comment;
        }
    }

    internal sealed class SteeringMailbox
    {
        private readonly object _sync = new();
        private readonly List<string> _comments = [];

        public void Enqueue(string comment)
        {
            lock (_sync)
                _comments.Add(comment);
        }

        public IReadOnlyList<string> TakeAll()
        {
            lock (_sync)
            {
                if (_comments.Count == 0)
                    return [];

                var comments = _comments.ToArray();
                _comments.Clear();
                return comments;
            }
        }
    }
}
