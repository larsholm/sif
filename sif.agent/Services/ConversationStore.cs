using System.Text.Json;
using System.Text.Json.Serialization;

namespace sif.agent.Services;

/// <summary>
/// Durable, per-conversation storage. The session index is deliberately kept
/// separate from message payloads so the resume list never has to load every
/// saved conversation into memory.
/// </summary>
internal sealed class ConversationStore
{
    private const string ActiveStatus = "active";
    private const string ClosedStatus = "closed";
    private static readonly object FileLock = new();
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };
    private readonly string _rootPath;

    private ConversationStore(string rootPath, ConversationSession session)
    {
        _rootPath = rootPath;
        Session = session;
    }

    public ConversationSession Session { get; private set; }

    private string SessionPath => Path.Combine(_rootPath, Session.Id);
    private string MetadataPath => Path.Combine(SessionPath, "session.json");
    private string HistoryPath => Path.Combine(SessionPath, "history.json");

    public static ConversationStore Create(string? model = null)
        => Create(DefaultRootPath, model, Environment.CurrentDirectory);

    // Test-only overloads: production callers should use the default user data path.
    internal static ConversationStore Create(string rootPath, string? model)
        => Create(rootPath, model, Environment.CurrentDirectory);

    internal static ConversationStore Create(string rootPath, string? model, string workingDirectory)
    {
        var now = DateTimeOffset.UtcNow;
        var session = new ConversationSession(
            "chat_" + Guid.NewGuid().ToString("N")[..12],
            now.ToString("O"),
            now.ToString("O"),
            ActiveStatus,
            0,
            "New conversation",
            model,
            ContextStore.GetSessionId(),
            NormalizeDirectory(workingDirectory));
        var store = new ConversationStore(rootPath, session);
        store.Save([]);
        return store;
    }

    /// <param name="history">The full conversation to persist.</param>
    /// <param name="model">The model now answering this chat; omit to keep the recorded one.</param>
    public void Save(IReadOnlyList<ChatMessage> history, string? model = null)
    {
        var messages = history.Select(message => new StoredChatMessage(
            message.Role,
            message.Content,
            message.ToolCallId,
            message.Images.Count > 0 ? message.Images : null,
            message.ToolCalls.Count > 0 ? message.ToolCalls : null)).ToList();
        var firstUserMessage = messages.FirstOrDefault(message =>
            message.Role.Equals("user", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(message.Content));
        var now = DateTimeOffset.UtcNow.ToString("O");
        Session = Session with
        {
            UpdatedAt = now,
            Status = ActiveStatus,
            MessageCount = messages.Count,
            Preview = MakePreview(messages),
            Model = string.IsNullOrWhiteSpace(model) ? Session.Model : model,
            Title = firstUserMessage == null ? null : Session.Title ?? MakeTitle(firstUserMessage.Content),
            HasUserMessages = messages.Any(message =>
                message.Role.Equals("user", StringComparison.OrdinalIgnoreCase))
        };

        lock (FileLock)
        {
            Directory.CreateDirectory(SessionPath);
            WriteJsonAtomically(HistoryPath, messages);
            WriteJsonAtomically(MetadataPath, Session);
        }

        SessionFeed.Publish(history, Session);
    }

    public void SetGoal(ConversationGoal? goal)
    {
        Session = Session with
        {
            Goal = goal,
            UpdatedAt = DateTimeOffset.UtcNow.ToString("O")
        };
        WriteMetadata();
        SessionFeed.Publish(Session);
    }

    public void Close()
    {
        Session = Session with { Status = ClosedStatus, UpdatedAt = DateTimeOffset.UtcNow.ToString("O") };
        WriteMetadata();
    }

    /// <summary>
    /// Closes this conversation, leaving its history and goal resumable, and returns
    /// a new empty one with its own context store.
    /// </summary>
    public ConversationStore StartNew(string? model)
    {
        Close();
        ContextStore.StartNewSession();
        return Create(_rootPath, model);
    }

    public static IReadOnlyList<ConversationSession> List()
        => List(DefaultRootPath);

    internal static IReadOnlyList<ConversationSession> List(string rootPath)
    {
        if (!Directory.Exists(rootPath))
            return [];

        var sessions = new List<ConversationSession>();
        foreach (var path in Directory.EnumerateFiles(rootPath, "session.json", SearchOption.AllDirectories))
        {
            TryReadMetadata(path, sessions);
        }

        return sessions
            .Where(session => session.HasUserMessages == true)
            .OrderByDescending(session => ParseTimestamp(session.UpdatedAt))
            .ThenByDescending(session => session.Id, StringComparer.Ordinal)
            .ToList();
    }

    public static ConversationSession? FindMostRecentActive()
        => FindMostRecentActive(DefaultRootPath, Environment.CurrentDirectory);

    internal static ConversationSession? FindMostRecentActive(string rootPath, string workingDirectory)
    {
        var normalizedWorkingDirectory = NormalizeDirectory(workingDirectory);
        return List(rootPath).FirstOrDefault(session =>
            string.Equals(session.Status, ActiveStatus, StringComparison.OrdinalIgnoreCase) &&
            IsSameDirectory(session.WorkingDirectory, normalizedWorkingDirectory));
    }

    public static bool TryOpen(string id, out ConversationStore? store, out List<ChatMessage>? history, out string error)
        => TryOpen(DefaultRootPath, id, out store, out history, out error);

    internal static bool TryOpen(string rootPath, string id, out ConversationStore? store, out List<ChatMessage>? history, out string error)
    {
        store = null;
        history = null;
        error = "";

        var matches = List(rootPath)
            .Where(session => session.Id.Equals(id, StringComparison.OrdinalIgnoreCase) ||
                              session.Id.StartsWith(id, StringComparison.OrdinalIgnoreCase) ||
                              (session.Id.StartsWith("chat_", StringComparison.OrdinalIgnoreCase) &&
                               session.Id["chat_".Length..].StartsWith(id, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        if (matches.Count == 0)
        {
            error = $"No saved conversation matches '{id}'.";
            return false;
        }

        if (matches.Count > 1)
        {
            error = $"More than one saved conversation matches '{id}'. Use a longer id.";
            return false;
        }

        var session = matches[0];
        var historyPath = Path.Combine(rootPath, session.Id, "history.json");
        try
        {
            if (!File.Exists(historyPath))
            {
                error = $"Saved conversation '{session.Id}' has no history file.";
                return false;
            }

            var saved = JsonSerializer.Deserialize<List<StoredChatMessage>>(File.ReadAllText(historyPath), JsonOptions);
            if (saved == null)
            {
                error = $"Saved conversation '{session.Id}' could not be read.";
                return false;
            }

            history = saved.Select(message => new ChatMessage(message.Role, message.Content, message.ToolCallId, message.Images, message.ToolCalls)).ToList();
            if (!string.IsNullOrWhiteSpace(session.ContextSessionId))
                ContextStore.UseSession(session.ContextSessionId);
            store = new ConversationStore(rootPath, session with { Status = ActiveStatus, Title = session.DisplayTitle });
            store.WriteMetadata();
            return true;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or ArgumentException)
        {
            error = $"Could not load saved conversation '{session.Id}': {ex.Message}";
            return false;
        }
    }

    private void WriteMetadata()
    {
        lock (FileLock)
        {
            Directory.CreateDirectory(SessionPath);
            WriteJsonAtomically(MetadataPath, Session);
        }
    }

    private static string DefaultRootPath
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".sif", "conversations");

    private static void TryReadMetadata(string path, ICollection<ConversationSession> sessions)
    {
        try
        {
            var session = JsonSerializer.Deserialize<ConversationSession>(File.ReadAllText(path), JsonOptions);
            if (session != null && !string.IsNullOrWhiteSpace(session.Id))
            {
                session = EnsureHasUserMessagesMetadata(path, session);
                sessions.Add(session);
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // A corrupt or half-written session must not prevent the user from
            // resuming any other conversation.
        }
    }

    private static ConversationSession EnsureHasUserMessagesMetadata(string metadataPath, ConversationSession session)
    {
        if (session.HasUserMessages.HasValue)
            return session;

        var directory = Path.GetDirectoryName(metadataPath);
        var historyPath = directory == null ? "" : Path.Combine(directory, "history.json");
        var hasUserMessages = false;

        if (historyPath.Length > 0 && File.Exists(historyPath))
        {
            var saved = JsonSerializer.Deserialize<List<StoredChatMessage>>(File.ReadAllText(historyPath), JsonOptions);
            hasUserMessages = saved?.Any(message =>
                message.Role.Equals("user", StringComparison.OrdinalIgnoreCase)) == true;
        }

        var migrated = session with { HasUserMessages = hasUserMessages };
        lock (FileLock)
            WriteJsonAtomically(metadataPath, migrated);
        return migrated;
    }

    private static void WriteJsonAtomically<T>(string path, T value)
    {
        var temporaryPath = path + ".tmp";
        var json = JsonSerializer.Serialize(value, JsonOptions);
        using (var stream = new FileStream(temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var writer = new StreamWriter(stream))
        {
            writer.Write(json);
            writer.Flush();
            stream.Flush(flushToDisk: true);
        }

        File.Move(temporaryPath, path, overwrite: true);
    }

    private static string MakePreview(IReadOnlyList<StoredChatMessage> messages)
    {
        var firstUserMessage = messages.FirstOrDefault(message => message.Role.Equals("user", StringComparison.OrdinalIgnoreCase));
        var text = firstUserMessage?.Content ?? messages.LastOrDefault()?.Content ?? "New conversation";
        var normalized = text.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ').Trim();
        return normalized.Length <= 120 ? normalized : normalized[..117] + "...";
    }

    internal static string MakeTitle(string? text)
    {
        var normalized = string.Join(" ", (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (normalized.Length == 0)
            return "Untitled chat";
        if (normalized.Length <= 60)
            return normalized;

        var end = normalized.LastIndexOf(' ', 57);
        if (end < 30)
            end = 57;
        // Avoid splitting a Unicode surrogate pair in a long word.
        if (char.IsHighSurrogate(normalized[end - 1]))
            end--;
        return normalized[..end] + "...";
    }

    private static DateTimeOffset ParseTimestamp(string timestamp)
        => DateTimeOffset.TryParse(timestamp, out var value) ? value : DateTimeOffset.MinValue;

    private static string NormalizeDirectory(string path)
        => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static bool IsSameDirectory(string? savedDirectory, string normalizedWorkingDirectory)
    {
        if (string.IsNullOrWhiteSpace(savedDirectory))
            return false;

        try
        {
            return string.Equals(
                NormalizeDirectory(savedDirectory),
                normalizedWorkingDirectory,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }
}

internal sealed record ConversationSession(
    string Id,
    string CreatedAt,
    string UpdatedAt,
    string Status,
    int MessageCount,
    string Preview,
    string? Model,
    string? ContextSessionId = null,
    string? WorkingDirectory = null,
    ConversationGoal? Goal = null,
    bool? HasUserMessages = null,
    string? Title = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string DisplayTitle => ConversationStore.MakeTitle(string.IsNullOrWhiteSpace(Title) ? Preview : Title);
}

internal sealed record StoredChatMessage(
    string Role,
    string Content,
    string? ToolCallId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<ChatImage>? Images = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<ModelRequestToolCall>? ToolCalls = null);
