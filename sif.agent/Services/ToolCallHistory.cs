using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace sif.agent.Services;

/// <summary>
/// Turns stored history into messages a provider accepts. History keeps an
/// assistant message with its tool calls followed by one tool message per result,
/// but cancelling a turn, compaction and /context drop can leave either half alone,
/// and providers reject requests with unpaired halves.
/// </summary>
internal static class ToolCallHistory
{
    private const int MinShrunkArgumentChars = 200;

    // Arguments are model input, not HTML; the default encoder would inflate code.
    private static readonly JsonSerializerOptions ArgumentJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>
    /// Returns history where every tool call is directly followed by its result.
    /// Unanswered calls are left out, and results without a call become assistant
    /// text. With <paramref name="toolCallsAsText"/>, pairs become assistant text
    /// too, for requests that cannot carry tool messages.
    /// </summary>
    internal static List<ChatMessage> ForRequest(IReadOnlyList<ChatMessage> history, bool toolCallsAsText = false)
    {
        var messages = new List<ChatMessage>(history.Count);
        for (var i = 0; i < history.Count; i++)
        {
            var message = history[i];
            if (message.Role == "tool")
            {
                messages.Add(OrphanedResult(message));
                continue;
            }

            if (message.ToolCalls.Count == 0)
            {
                messages.Add(message);
                continue;
            }

            // Some servers reuse ids between rounds or leave them empty, so pair
            // only within this round, and use each result once.
            var results = new List<ChatMessage>();
            while (i + 1 < history.Count && history[i + 1].Role == "tool")
                results.Add(history[++i]);

            var answered = new List<(ModelRequestToolCall Call, ChatMessage Result)>();
            foreach (var call in message.ToolCalls)
            {
                var index = results.FindIndex(result => result.ToolCallId == call.Id);
                if (index < 0)
                    continue;
                answered.Add((call, results[index]));
                results.RemoveAt(index);
            }

            if (toolCallsAsText)
            {
                if (message.Content.Length > 0)
                    messages.Add(new ChatMessage("assistant", message.Content));
                messages.AddRange(answered.Select(pair => new ChatMessage(
                    "assistant",
                    $"Tool call from prior turn: {pair.Call.Name} with arguments: {pair.Call.Arguments}\nResult:\n{pair.Result.Content}")));
            }
            else if (answered.Count > 0)
            {
                messages.Add(message.With(message.Content, answered.Select(pair => pair.Call).ToArray()));
                messages.AddRange(answered.Select(pair => pair.Result));
            }
            else if (message.Content.Length > 0)
            {
                messages.Add(new ChatMessage("assistant", message.Content));
            }

            messages.AddRange(results.Select(OrphanedResult));
        }

        return messages;
    }

    private static ChatMessage OrphanedResult(ChatMessage message) =>
        new("assistant", $"Prior tool result:\n{message.Content}");

    /// <summary>
    /// Shortens the argument values of tool calls to about <paramref name="characterLimit"/>
    /// characters in total. Arguments stay a JSON object, which providers and chat
    /// templates require; <paramref name="store"/> keeps the originals and returns their id.
    /// </summary>
    internal static IReadOnlyList<ModelRequestToolCall> ShrinkArguments(
        IReadOnlyList<ModelRequestToolCall> calls,
        int characterLimit,
        Func<ModelRequestToolCall, string> store)
    {
        var share = characterLimit / Math.Max(1, calls.Count);
        return calls
            .Select(call => call.Arguments.Length <= share
                ? call
                : call with { Arguments = ShrinkArguments(call.Arguments, share, store(call)) })
            .ToArray();
    }

    private static string ShrinkArguments(string arguments, int characterLimit, string storedId)
    {
        string Shorten(string value, int limit) => value.Length <= limit
            ? value
            : value[..limit] + $"\n... ({value.Length - limit:N0} more chars; full arguments stored as {storedId}; use ctx_read with that id)";

        try
        {
            if (JsonNode.Parse(arguments) is JsonObject parsed && parsed.Count > 0)
            {
                var limit = Math.Max(MinShrunkArgumentChars, characterLimit / parsed.Count);
                var shrunk = new JsonObject();
                foreach (var (name, value) in parsed)
                {
                    var text = value is JsonValue scalar && scalar.TryGetValue<string>(out var s)
                        ? s
                        : value?.ToJsonString(ArgumentJsonOptions) ?? "null";
                    shrunk[name] = text.Length <= limit ? value?.DeepClone() : Shorten(text, limit);
                }
                return shrunk.ToJsonString(ArgumentJsonOptions);
            }
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            // Malformed or duplicate-key arguments: keep a prefix as plain text below.
        }

        return new JsonObject
        {
            ["shortened_arguments"] = Shorten(arguments, Math.Max(MinShrunkArgumentChars, characterLimit))
        }.ToJsonString(ArgumentJsonOptions);
    }
}
