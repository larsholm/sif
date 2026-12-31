using System.Text;
using System.Threading.Channels;
using sif.agent.Services;
using sif.hub;

namespace sif.agent;

/// <summary>
/// The current state of this chat as the hub shows it. The chat writes to it as things
/// happen; <see cref="HubLink"/> sends what changed. Without a hub it does nothing.
/// </summary>
internal static class SessionFeed
{
    internal const int MaxItems = 300;
    internal const int MaxLiveLength = 20_000;
    private const int MaxMessageLength = 20_000;
    private const int MaxToolResultLength = 8_000;
    private const int ItemsPerUpdate = 20;
    private const string NewTitle = "New chat";

    private static readonly string Id = Guid.NewGuid().ToString("N");
    private static readonly Lock Sync = new();
    private static readonly StringBuilder LiveText = new();
    private static readonly Channel<bool> Changes = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    private static bool _enabled;
    private static HubSessionState _state = NewState();
    private static ChatMessage[] _messages = [];
    private static string _liveKind = "";
    private static int _liveBlock;

    public static bool IsWorking
    {
        get
        {
            lock (Sync)
                return _state.Status == HubStatus.Working;
        }
    }

    public static ChannelReader<bool> Changed => Changes.Reader;

    public static void Enable()
    {
        lock (Sync)
            _enabled = true;
    }

    internal static void Reset()
    {
        lock (Sync)
        {
            _enabled = false;
            _state = NewState();
            _messages = [];
            ClearLive();
        }
    }

    private static HubSessionState NewState() =>
        new(Id, Environment.CurrentDirectory, NewTitle, null, HubStatus.Working);

    public static void Publish(IReadOnlyList<ChatMessage> history, ConversationSession session) => Update(() =>
    {
        _messages = history.Where(message => message.Role != "system").ToArray();
        // Whatever was streaming is part of the history now.
        ClearLive();
        SetSession(session);
    });

    public static void Publish(ConversationSession session) => Update(() => SetSession(session));

    private static void SetSession(ConversationSession session) => _state = _state with
    {
        // Without a message from the user, the title would be the start of the system prompt.
        Title = session.HasUserMessages == false ? NewTitle : session.DisplayTitle,
        Model = session.Model,
        Goal = session.Goal?.IsActive == true ? session.Goal.Condition : null
    };

    public static void SetWaiting() => Update(() =>
    {
        ClearLive();
        _state = _state with { Status = HubStatus.Waiting };
    });

    public static void SetWorking() => Update(() => _state = _state with { Status = HubStatus.Working, Notice = null });

    public static void SetApproval(HubApproval? approval) => Update(() => _state = _state with { Approval = approval });

    /// <summary>A line for the hub about something that is not part of the chat, such as an error.</summary>
    public static void SetNotice(string? notice) => Update(() => _state = _state with { Notice = notice });

    public static void Thinking(string text) => Stream("thinking", text);

    public static void Writing(string text) => Stream("text", text);

    public static void RunningTool(string name, string argumentsJson)
    {
        lock (Sync)
        {
            if (!_enabled)
                return;
        }

        var detail = Shorten($"{name} {Describe(name, argumentsJson)}", MaxToolResultLength);
        Update(() =>
        {
            ClearLive();
            _liveKind = "tool";
            LiveText.Append(detail);
        });
    }

    private static void Stream(string kind, string text)
    {
        if (text.Length == 0)
            return;

        Update(() =>
        {
            if (_liveKind != kind)
            {
                ClearLive();
                _liveKind = kind;
            }

            LiveText.Append(text);
            if (LiveText.Length > MaxLiveLength)
            {
                // Keep the end, which has to be sent again as a new block.
                LiveText.Remove(0, LiveText.Length - MaxLiveLength / 2);
                _liveBlock++;
            }
        });
    }

    private static void ClearLive()
    {
        _liveKind = "";
        LiveText.Clear();
        _liveBlock++;
    }

    private static void Update(Action change)
    {
        lock (Sync)
        {
            if (!_enabled)
                return;
            change();
        }

        Changes.Writer.TryWrite(true);
    }

    /// <summary>Works out what one connection to the hub has yet to be sent.</summary>
    internal sealed class Cursor
    {
        private HubSessionState? _sentState;
        private ChatMessage[]? _sent;
        private int _start;
        private int _sentLiveBlock = -1;
        private int _sentLiveLength;

        public IReadOnlyList<HubUpdate> TakeUpdates()
        {
            HubSessionState state;
            ChatMessage[] messages;
            HubLive? live = null;
            lock (Sync)
            {
                state = _state;
                messages = _messages;
                if (_liveBlock != _sentLiveBlock || LiveText.Length != _sentLiveLength)
                {
                    var from = _liveBlock == _sentLiveBlock ? _sentLiveLength : 0;
                    live = new HubLive(_liveKind, from, LiveText.ToString(from, LiveText.Length - from));
                    _sentLiveBlock = _liveBlock;
                    _sentLiveLength = LiveText.Length;
                }
            }

            var updates = new List<HubUpdate>();
            if (state != _sentState)
            {
                updates.Add(new HubUpdate(state));
                _sentState = state;
            }

            AddItems(updates, messages);
            if (live is not null)
                updates.Add(new HubUpdate(Live: live));
            return updates;
        }

        private void AddItems(List<HubUpdate> updates, ChatMessage[] messages)
        {
            // Compaction, rollbacks and /clear replace messages, so compare rather than
            // assume that the history only grows.
            var known = _sent ?? [];
            var view = messages.Skip(_start).ToArray();
            var keep = CountCommon(known, view);
            if (keep == 0 || view.Length > MaxItems * 2)
            {
                _start = Math.Max(0, messages.Length - MaxItems);
                view = messages[_start..];
                keep = CountCommon(known, view);
            }

            if (_sent is not null && keep == known.Length && keep == view.Length)
                return;

            _sent = view;
            do
            {
                var items = view.Skip(keep).Take(ItemsPerUpdate).Select(ToItem).ToArray();
                updates.Add(new HubUpdate(Keep: keep, Items: items));
                keep += items.Length;
            } while (keep < view.Length);
        }

        private static int CountCommon(ChatMessage[] left, ChatMessage[] right)
        {
            var count = 0;
            while (count < left.Length && count < right.Length && ReferenceEquals(left[count], right[count]))
                count++;
            return count;
        }
    }

    private static HubItem ToItem(ChatMessage message)
    {
        var text = message.ContentWithImageNotes();
        if (message.Role == "user")
        {
            // Added for the model, not written by the user.
            var editorContext = text.IndexOf("\n\n<editor_context ", StringComparison.Ordinal);
            if (editorContext >= 0)
                text = text[..editorContext];
        }

        return new HubItem(
            message.Role,
            Shorten(text, message.Role == "tool" ? MaxToolResultLength : MaxMessageLength),
            message.ToolCalls.Count == 0
                ? null
                : message.ToolCalls.Select(call => new HubToolCall(call.Name, Describe(call.Name, call.Arguments))).ToArray());
    }

    private static string Describe(string toolName, string argumentsJson) =>
        string.Join('\n', ToolCallDisplay.Describe(toolName, argumentsJson).Select(line => line.Text));

    private static string Shorten(string text, int maxLength)
    {
        if (text.Length <= maxLength)
            return text;

        var length = char.IsHighSurrogate(text[maxLength - 1]) ? maxLength - 1 : maxLength;
        return $"{text[..length]}\n... ({text.Length - length:N0} more chars)";
    }
}
