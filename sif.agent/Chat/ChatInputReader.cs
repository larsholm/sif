using System.Text;
using Spectre.Console;
using sif.agent.Services;

namespace sif.agent;

/// <summary>
/// The chat prompt's line editor: multi-line input, history, bracketed paste,
/// slash-command suggestions and #file completion.
/// </summary>
internal static class ChatInputReader
{
    internal readonly record struct SlashSuggestion(string Insert, string Display, string Description);

    private static readonly (string Name, string Description, bool TakesArgs)[] ChatSlashCommands =
    [
        ("/help", "Show available commands", false),
        ("/clear", "Clear conversation history and the active goal; keep the system prompt", false),
        ("/compact", "Summarize older conversation history now", false),
        ("/context", "Show the last model request and persisted-state summary", true),
        ("/goal", "Set, inspect, or clear a session goal", true),
        ("/hub", "Show the connection to your sif hub", false),
        ("/image", "Attach an image file, or the clipboard image, to your next message", true),
        ("/model", "Select a saved profile or provider model, or switch by name", true),
        ("/resume", "Load a saved conversation", true),
        ("/sys", "Change the system prompt", true),
        ("/vscode", "Show detected VS Code terminal/editor context", false),
        ("/debug", "Show recent errors", true),
        ("/quit", "Exit the chat session", false),
        ("/exit", "Exit the chat session", false),
    ];

    private static readonly Dictionary<string, (string Name, string Description, bool TakesArgs)[]> ChatSlashSubcommands =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["/context"] =
            [
                ("stats", "Show the last model request and persisted-state summary", false),
                ("full", "Show the complete last model request and tool schemas", false),
                ("history", "Show persisted conversation history", false),
                ("list", "List stored context entries", false),
                ("search", "Search stored context", true),
                ("read", "Read a stored entry by id, optionally focused by query", true),
                ("delete", "Delete a stored context entry", true),
                ("drop", "Remove recent non-system chat messages", true),
                ("clear", "Clear conversation history and keep the system prompt", false),
                ("clear-history", "Clear conversation history and keep the system prompt", false),
                ("clear-store", "Delete stored context entries for this session", false),
                ("clear all", "Clear chat history and stored context", false),
                ("help", "Show available commands", false),
            ],
            ["/model"] =
            [
                ("list", "List model profiles and show current one", false),
            ],
            ["/image"] =
            [
                ("clear", "Remove images not yet sent", false),
            ],
            ["/goal"] =
            [
                ("clear", "Clear the active goal", false),
            ],
            ["/debug"] =
            [
                ("latest", "Show full details of the most recent error", false),
                ("list", "Show recent error entries", false),
            ],
        };

    internal static List<SlashSuggestion> ComputeSlashSuggestions(string text)
    {
        if (text.Length == 0 || text[0] != '/' || text.Contains('\n'))
            return [];

        var firstSpace = text.IndexOf(' ');
        if (firstSpace < 0)
        {
            return ChatSlashCommands
                .Where(c => c.Name.StartsWith(text, StringComparison.OrdinalIgnoreCase))
                .Select(c => new SlashSuggestion(c.Name + (c.TakesArgs ? " " : ""), c.Name, c.Description))
                .Take(8)
                .ToList();
        }

        var head = text[..firstSpace];
        if (!ChatSlashSubcommands.TryGetValue(head, out var subs))
            return [];

        var rest = text[(firstSpace + 1)..].TrimStart();
        return subs
            .Where(s => s.Name.StartsWith(rest, StringComparison.OrdinalIgnoreCase))
            .Select(s => new SlashSuggestion(
                head + " " + s.Name + (s.TakesArgs ? " " : ""),
                head + " " + s.Name,
                s.Description))
            .Take(8)
            .ToList();
    }

    // Pressing Enter on a partial top-level command (e.g. "/c") runs the
    // highlighted suggestion ("/clear") instead of submitting the fragment.
    // Subcommands and arguments are left alone so free-form text is never rewritten.
    internal static string ResolveSlashSubmission(string text, int suggestionIndex = 0)
    {
        if (text.Contains(' '))
            return text;

        var suggestions = ComputeSlashSuggestions(text);
        if (suggestions.Count == 0 || suggestions.Any(s => s.Display.Equals(text, StringComparison.OrdinalIgnoreCase)))
            return text;

        return suggestions[Math.Clamp(suggestionIndex, 0, suggestions.Count - 1)].Display;
    }

    // What was typed but not sent when a message from the hub took its place.
    private static string _draft = "";

    internal static async Task<string?> ReadAsync(Lazy<List<string>> files, List<string> inputHistory)
    {
        SessionFeed.SetWaiting();
        try
        {
            return await ReadInputAsync(files, inputHistory);
        }
        finally
        {
            SessionFeed.SetWorking();
        }
    }

    private static async Task<string?> ReadInputAsync(Lazy<List<string>> files, List<string> inputHistory)
    {
        const string PromptText = "> ";
        const string PromptMarkup = "[blue]>[/] ";
        var sb = new StringBuilder();
        int cursor = 0;
        int historyIndex = inputHistory.Count;
        string? historyDraft = null;
        int renderedRowCount = 1;
        int renderedCursorRow = 0;
        var currentSuggestions = new List<SlashSuggestion>();
        int suggestionIndex = 0;
        bool suggestionNavigated = false;
        bool suggestionsDismissed = false;
        bool suggestionNavigationInProgress = false;
        string suggestionFilter = "";
        bool redrawPending = false;

        void Redraw()
        {
            var width = Math.Max(Console.WindowWidth - 1, 1);
            var indent = PromptText.Length; // visible characters in "> "
            var effectiveWidth = Math.Max(width - indent, 1);
            var text = sb.ToString();

            // While arrowing through suggestions the input holds the highlighted
            // command, but the list stays filtered by what was originally typed.
            if (!suggestionNavigationInProgress && text != suggestionFilter)
            {
                suggestionFilter = text;
                suggestionsDismissed = false;
                suggestionNavigated = false;
                suggestionIndex = 0;
            }
            currentSuggestions = suggestionsDismissed ? [] : ComputeSlashSuggestions(suggestionFilter);
            if (suggestionIndex >= currentSuggestions.Count)
                suggestionIndex = 0;

            var lines = text.Split('\n');
            var wrappedLines = lines
                .Select(line => TerminalInputLayout.WrapLine(line, effectiveWidth))
                .ToList();
            var visibleLines = wrappedLines.Sum(line => line.Count);
            var cursorPosition = TerminalInputLayout.GetCursorPosition(text, cursor, effectiveWidth, indent);

            // Move from the old cursor position back to the top of the previous render.
            for (int i = 0; i < renderedCursorRow; i++)
                Console.Write("\x1b[A");

            // Clear the whole previous render, including rows left behind after deletions.
            Console.Write("\r");
            for (int i = 0; i < renderedRowCount; i++)
            {
                Console.Write("\x1b[2K");
                if (i < renderedRowCount - 1)
                    Console.Write("\x1b[B");
            }

            for (int i = 0; i < renderedRowCount - 1; i++)
                Console.Write("\x1b[A");

            // Re-render from scratch and wrap manually so long input lines have stable rows.
            AnsiConsole.Write(new Markup(PromptMarkup));
            for (int i = 0; i < wrappedLines.Count; i++)
            {
                var segments = wrappedLines[i];
                for (int segmentIndex = 0; segmentIndex < segments.Count; segmentIndex++)
                {
                    if (segmentIndex > 0)
                        Console.Write("\n" + new string(' ', indent));

                    Console.Write(segments[segmentIndex]);
                }

                if (i < wrappedLines.Count - 1) Console.Write("\n" + new string(' ', indent));
            }

            if (currentSuggestions.Count > 0)
            {
                var pad = currentSuggestions.Max(s => s.Display.Length) + 2;
                for (int i = 0; i < currentSuggestions.Count; i++)
                {
                    var suggestion = currentSuggestions[i];
                    var line = "  " + suggestion.Display.PadRight(pad) + suggestion.Description;
                    if (line.Length > width)
                        line = line[..width];
                    Console.Write("\n" + (i == suggestionIndex ? "\x1b[1;36m" : "\x1b[2m") + line + "\x1b[0m");
                }
            }

            var totalRows = visibleLines + currentSuggestions.Count;
            for (int i = 0; i < totalRows - cursorPosition.Row - 1; i++)
                Console.Write("\x1b[A");

            Console.Write("\r");
            for (int i = 0; i < cursorPosition.Column; i++)
                Console.Write("\x1b[C");

            renderedRowCount = totalRows;
            renderedCursorRow = cursorPosition.Row;
            redrawPending = false;
        }

        void SetInput(string text)
        {
            sb.Clear();
            sb.Append(text);
            cursor = sb.Length;
            Redraw();
        }

        void MoveCursorToRenderedBottom()
        {
            for (int i = 0; i < renderedRowCount - renderedCursorRow - 1; i++)
                Console.Write("\x1b[B");

            Console.Write("\r");
        }

        bool TryReadEscapeSequence(string sequence)
        {
            foreach (var expected in sequence)
            {
                var waited = 0;
                while (!Console.KeyAvailable && waited < 50)
                {
                    Thread.Sleep(2);
                    waited += 2;
                }

                if (!Console.KeyAvailable)
                    return false;

                var next = Console.ReadKey(intercept: true);
                if (next.KeyChar != expected)
                    return false;
            }

            return true;
        }

        async Task<string> ReadBracketedPasteAsync()
        {
            var pasted = new BracketedPasteBuffer();

            while (true)
            {
                if (!Console.KeyAvailable)
                {
                    await Task.Delay(20);
                    continue;
                }

                var next = Console.ReadKey(intercept: true);
                if (pasted.Append(next.KeyChar))
                    return pasted.GetText();
            }
        }

        Console.Write("\u001b[?2004h");
        try
        {
            AnsiConsole.Write(new Markup(PromptMarkup));
            if (_draft.Length > 0)
            {
                SetInput(_draft);
                _draft = "";
            }

            while (true)
            {
                if (!Console.KeyAvailable)
                {
                    if (RemoteControl.TryTakeInput(out var remoteInput))
                    {
                        _draft = sb.ToString();
                        suggestionsDismissed = true;
                        suggestionFilter = remoteInput;
                        SetInput(remoteInput);
                        MoveCursorToRenderedBottom();
                        AnsiConsole.MarkupLine("\n[dim](from the hub)[/]");
                        return remoteInput;
                    }

                    await Task.Delay(20);
                    continue;
                }

                var key = Console.ReadKey(intercept: true);
                var hasQueuedWindowsInput = OperatingSystem.IsWindows() && Console.KeyAvailable;

                void RedrawAfterEdit()
                {
                    if (hasQueuedWindowsInput)
                        redrawPending = true;
                    else
                        Redraw();
                }

                if (key.Key == ConsoleKey.Escape && TryReadEscapeSequence("[200~"))
                {
                    var pasted = await ReadBracketedPasteAsync();
                    sb.Insert(cursor, pasted);
                    cursor += pasted.Length;
                    Redraw();
                    continue;
                }

                // Windows console hosts that do not emit bracketed-paste markers
                // queue pasted text as ordinary key events. If more input follows an
                // Enter, keep it as part of the paste instead of submitting one line.
                if (OperatingSystem.IsWindows() &&
                    TerminalInputClassifier.IsQueuedPasteNewline(key, hasQueuedWindowsInput))
                {
                    sb.Insert(cursor, '\n');
                    cursor++;
                    RedrawAfterEdit();
                    continue;
                }

                void AcceptSuggestion()
                {
                    SetInput(currentSuggestions[suggestionIndex].Insert);
                }

                // Fill the highlighted suggestion into the input line while keeping
                // the list filtered by what was originally typed.
                void NavigateToSuggestion()
                {
                    suggestionNavigationInProgress = true;
                    try
                    {
                        SetInput(currentSuggestions[suggestionIndex].Insert);
                    }
                    finally
                    {
                        suggestionNavigationInProgress = false;
                    }
                }

                void ClearSuggestions()
                {
                    if (currentSuggestions.Count == 0)
                        return;
                    suggestionFilter = sb.ToString();
                    suggestionsDismissed = true;
                    Redraw();
                }

                if (key.Key == ConsoleKey.Enter)
                {
                    if (redrawPending)
                        Redraw();

                    if (key.Modifiers.HasFlag(ConsoleModifiers.Alt))
                    {
                        sb.Insert(cursor, '\n');
                        cursor++;
                        Redraw();
                        continue;
                    }
                    if (currentSuggestions.Count > 0 && suggestionNavigated)
                    {
                        AcceptSuggestion();
                        continue;
                    }
                    if (currentSuggestions.Count > 0)
                    {
                        var resolved = ResolveSlashSubmission(sb.ToString(), suggestionIndex);
                        if (resolved != sb.ToString())
                        {
                            sb.Clear();
                            sb.Append(resolved);
                            cursor = sb.Length;
                        }
                    }
                    ClearSuggestions();
                    MoveCursorToRenderedBottom();
                    Console.WriteLine();
                    return sb.ToString();
                }

                if (key.Key == ConsoleKey.Backspace)
                {
                    if (cursor > 0)
                    {
                        sb.Remove(cursor - 1, 1);
                        cursor--;
                        Redraw();
                    }
                    continue;
                }

                if (key.Key == ConsoleKey.Delete)
                {
                    if (cursor < sb.Length)
                    {
                        sb.Remove(cursor, 1);
                        Redraw();
                    }
                    continue;
                }

                if (key.Key == ConsoleKey.UpArrow)
                {
                    if (currentSuggestions.Count > 0)
                    {
                        suggestionNavigated = true;
                        suggestionIndex = (suggestionIndex - 1 + currentSuggestions.Count) % currentSuggestions.Count;
                        NavigateToSuggestion();
                        continue;
                    }
                    if (inputHistory.Count > 0 && historyIndex > 0)
                    {
                        if (historyIndex == inputHistory.Count)
                            historyDraft = sb.ToString();

                        historyIndex--;
                        SetInput(inputHistory[historyIndex]);
                    }
                    continue;
                }

                if (key.Key == ConsoleKey.DownArrow)
                {
                    if (currentSuggestions.Count > 0)
                    {
                        suggestionNavigated = true;
                        suggestionIndex = (suggestionIndex + 1) % currentSuggestions.Count;
                        NavigateToSuggestion();
                        continue;
                    }
                    if (historyIndex < inputHistory.Count)
                    {
                        historyIndex++;
                        SetInput(historyIndex == inputHistory.Count ? historyDraft ?? "" : inputHistory[historyIndex]);
                    }
                    continue;
                }

                if (key.Key == ConsoleKey.Home)
                {
                    cursor = 0;
                    Redraw();
                    continue;
                }

                if (key.Key == ConsoleKey.End)
                {
                    cursor = sb.Length;
                    Redraw();
                    continue;
                }

                if (key.Key == ConsoleKey.LeftArrow)
                {
                    if (cursor > 0)
                    {
                        cursor--;
                        Redraw();
                    }
                    continue;
                }

                if (key.Key == ConsoleKey.RightArrow)
                {
                    if (cursor < sb.Length)
                    {
                        cursor++;
                        Redraw();
                    }
                    continue;
                }

                if (key.Modifiers.HasFlag(ConsoleModifiers.Control) && key.Key == ConsoleKey.C)
                {
                    ClearSuggestions();
                    return null;
                }

                if (key.Key == ConsoleKey.Escape)
                {
                    ClearSuggestions();
                    continue;
                }

                if (key.Key == ConsoleKey.Tab)
                {
                    if (currentSuggestions.Count > 0)
                    {
                        AcceptSuggestion();
                        continue;
                    }

                    // Find the word starting with # before the cursor
                    string currentText = sb.ToString();
                    int hashIdx = -1;
                    for (int i = cursor - 1; i >= 0; i--)
                    {
                        if (currentText[i] == '#') { hashIdx = i; break; }
                        if (char.IsWhiteSpace(currentText[i])) break;
                    }

                    if (hashIdx >= 0)
                    {
                        string prefix = currentText.Substring(hashIdx + 1, cursor - (hashIdx + 1));
                        var matches = files.Value
                            .Where(f => f.Contains(prefix, StringComparison.OrdinalIgnoreCase))
                            .ToList();

                        if (matches.Count > 0)
                        {
                            string? choice = null;
                            if (matches.Count == 1)
                            {
                                choice = matches[0];
                            }
                            else
                            {
                                choice = AnsiConsole.Prompt(
                                    new SelectionPrompt<string>()
                                        .Title("Select a file")
                                        .PageSize(10)
                                        .AddChoices(matches));
                            }

                            if (choice != null)
                            {
                                sb.Remove(hashIdx + 1, prefix.Length);
                                sb.Insert(hashIdx + 1, choice);
                                cursor = hashIdx + 1 + choice.Length;
                                Redraw();
                            }
                        }
                    }
                    continue;
                }
                else if (!char.IsControl(key.KeyChar))
                {
                    sb.Insert(cursor, key.KeyChar);
                    cursor++;
                    RedrawAfterEdit();
                }
            }
        }
        finally
        {
            Console.Write("\u001b[?2004l");
        }
    }

    internal static List<string> ListWorkspaceFiles()
    {
        var root = Environment.CurrentDirectory;
        var files = new List<string>();
        try
        {
            var excludeDirs = new HashSet<string> { ".git", "bin", "obj", "node_modules", ".vs", ".vscode", ".gemini" };

            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(root, file);
                var parts = relative.Split(Path.DirectorySeparatorChar);
                if (!parts.Any(p => excludeDirs.Contains(p) || p.StartsWith(".")))
                {
                    files.Add(relative.Replace(Path.DirectorySeparatorChar, '/'));
                }
            }
        }
        catch { }
        return files;
    }
}
