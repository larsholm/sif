using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace sif.hub;

/// <summary>
/// The sessions that report to the hub and the browsers watching them. Everything is kept in
/// memory: a session sends its whole transcript again whenever it connects.
/// </summary>
internal sealed class HubSessions(string hubName, TimeProvider time)
{
    /// <summary>How long a session that lost its connection stays listed.</summary>
    public static readonly TimeSpan OfflineLifetime = TimeSpan.FromMinutes(15);
    private const int MaxItems = 2000;
    private const int MaxLiveLength = 64_000;

    private readonly Dictionary<string, Session> _sessions = [];
    private readonly List<Watcher> _watchers = [];
    private readonly Lock _lock = new();

    /// <summary>One session's open connection. Commands written to it are sent to the session.</summary>
    internal sealed class Connection(HubMachine machine, Action abort)
    {
        public HubMachine Machine { get; } = machine;
        public Channel<HubCommand> Commands { get; } = Channel.CreateBounded<HubCommand>(100);
        public string? SessionKey { get; set; }
        public void Abort() => abort();
    }

    /// <summary>One browser tab. It gets the overview, and the transcript of the session it has open.</summary>
    internal sealed class Watcher(string? sessionKey)
    {
        public string? SessionKey { get; } = sessionKey;
        public Channel<string> Events { get; } = Channel.CreateBounded<string>(2000);
    }

    private sealed class Session
    {
        public required string Key { get; init; }
        public required HubSessionState State { get; set; }
        public required Connection Connection { get; set; }
        public DateTimeOffset? OfflineSince { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }
        public List<HubItem> Items { get; } = [];
        public string LiveKind { get; set; } = "";
        public StringBuilder LiveText { get; } = new();
    }

    /// <summary>Applies an update. Returns false if it breaks the protocol.</summary>
    public bool Apply(Connection connection, HubUpdate update)
    {
        lock (_lock)
        {
            if (connection.SessionKey is null)
            {
                if (update.State is not { } first || first.Id is not { Length: > 0 and <= 64 } || !first.Id.All(char.IsAsciiLetterOrDigit))
                    return false;

                // The machine is part of the key, so that one cannot take over another's sessions.
                var key = $"{connection.Machine.Id}-{first.Id}";
                connection.SessionKey = key;
                if (_sessions.TryGetValue(key, out var known))
                {
                    known.Connection.Abort();
                    known.Connection = connection;
                    known.OfflineSince = null;
                }
                else
                {
                    _sessions[key] = new Session { Key = key, State = first, Connection = connection };
                }
            }

            if (!_sessions.TryGetValue(connection.SessionKey, out var session) || session.Connection != connection)
                return false;

            if (update.Bye == true)
            {
                Remove(session);
                PublishOverview();
                return true;
            }

            if (update.Keep is { } keep)
            {
                var items = update.Items ?? [];
                if (keep < 0 || keep > session.Items.Count || keep + items.Count > MaxItems)
                    return false;

                session.Items.RemoveRange(keep, session.Items.Count - keep);
                session.Items.AddRange(items);
                PublishTo(session.Key, new { type = "items", keep, items });
            }

            if (update.Live is { } live)
            {
                if (live.Start < 0 || live.Start > session.LiveText.Length || live.Start + live.Text.Length > MaxLiveLength)
                    return false;

                session.LiveKind = live.Kind;
                session.LiveText.Length = live.Start;
                session.LiveText.Append(live.Text);
                PublishTo(session.Key, new { type = "live", live.Kind, live.Start, live.Text });
            }

            if (update.State is { } state)
                session.State = state;

            if (update.State is not null || update.Keep is not null)
            {
                session.UpdatedAt = time.GetUtcNow();
                PublishOverview();
            }

            return true;
        }
    }

    public void Disconnected(Connection connection)
    {
        lock (_lock)
        {
            connection.Commands.Writer.TryComplete();
            if (connection.SessionKey is { } key && _sessions.TryGetValue(key, out var session) && session.Connection == connection)
            {
                session.OfflineSince = time.GetUtcNow();
                PublishOverview();
            }
        }
    }

    public void RemoveOldOffline()
    {
        lock (_lock)
        {
            var old = _sessions.Values.Where(session => session.OfflineSince + OfflineLifetime < time.GetUtcNow()).ToList();
            old.ForEach(Remove);
            if (old.Count > 0)
                PublishOverview();
        }
    }

    public void RemoveMachine(string machineId)
    {
        lock (_lock)
        {
            foreach (var session in _sessions.Values.Where(session => session.Connection.Machine.Id == machineId).ToList())
            {
                session.Connection.Abort();
                Remove(session);
            }

            PublishOverview();
        }
    }

    /// <summary>
    /// Passes a command on. It is refused rather than kept when the session is offline: an
    /// instruction that arrives an hour late could do harm.
    /// </summary>
    public bool Send(string sessionKey, HubCommand command)
    {
        lock (_lock)
        {
            return _sessions.TryGetValue(sessionKey, out var session) &&
                   session.OfflineSince is null &&
                   session.Connection.Commands.Writer.TryWrite(command);
        }
    }

    public Watcher Watch(string? sessionKey)
    {
        lock (_lock)
        {
            var watcher = new Watcher(sessionKey);
            _watchers.Add(watcher);
            Publish(watcher, Overview());
            if (sessionKey is not null && _sessions.TryGetValue(sessionKey, out var session))
            {
                Publish(watcher, Serialize(new { type = "items", keep = 0, items = session.Items }));
                Publish(watcher, Serialize(new { type = "live", kind = session.LiveKind, start = 0, text = session.LiveText.ToString() }));
            }

            return watcher;
        }
    }

    public void Unwatch(Watcher watcher)
    {
        lock (_lock)
            _watchers.Remove(watcher);
    }

    private void Remove(Session session)
    {
        _sessions.Remove(session.Key);
        PublishTo(session.Key, new { type = "gone" });
    }

    private void PublishOverview()
    {
        if (_watchers.Count == 0)
            return;

        var overview = Overview();
        foreach (var watcher in _watchers)
            Publish(watcher, overview);
    }

    private void PublishTo(string sessionKey, object message)
    {
        string? json = null;
        foreach (var watcher in _watchers.Where(watcher => watcher.SessionKey == sessionKey))
            Publish(watcher, json ??= Serialize(message));
    }

    // A browser that cannot keep up is cut off. It reconnects and starts from a fresh copy.
    private static void Publish(Watcher watcher, string json)
    {
        if (!watcher.Events.Writer.TryWrite(json))
            watcher.Events.Writer.TryComplete();
    }

    private string Overview() => Serialize(new
    {
        type = "overview",
        hub = hubName,
        sessions = _sessions.Values
            .OrderByDescending(session => session.UpdatedAt)
            .Select(session => new
            {
                key = session.Key,
                machine = session.Connection.Machine.Name,
                online = session.OfflineSince is null,
                session.UpdatedAt,
                session.State.Directory,
                session.State.Title,
                session.State.Model,
                session.State.Status,
                session.State.Goal,
                session.State.Approval,
                session.State.Notice,
                last = Shorten(session.Items.LastOrDefault(item => item.Role == "assistant" && item.Text.Length > 0)?.Text)
            })
    });

    private static string? Shorten(string? text) => text is { Length: > 200 } ? text[..200] : text;

    private static string Serialize(object message) => JsonSerializer.Serialize(message, HubProtocol.Json);
}
