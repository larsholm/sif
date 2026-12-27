namespace sif.agent;

/// <summary>
/// Represents a chat message in the conversation.
/// </summary>
internal class ChatMessage
{
    public string Role { get; }
    public string Content { get; }

    /// <summary>On a tool message, the id of the call it answers.</summary>
    public string? ToolCallId { get; }

    /// <summary>Tools an assistant message called. Their results follow as tool messages.</summary>
    public IReadOnlyList<ModelRequestToolCall> ToolCalls { get; }

    /// <summary>Images sent with the message. Only user messages carry images to the model.</summary>
    public IReadOnlyList<ChatImage> Images { get; }

    public ChatMessage(string role, string content, string? toolCallId = null, IReadOnlyList<ChatImage>? images = null, IReadOnlyList<ModelRequestToolCall>? toolCalls = null)
    {
        Role = role.ToLowerInvariant();
        Content = content;
        ToolCallId = toolCallId;
        Images = images ?? [];
        ToolCalls = toolCalls ?? [];
    }

    /// <summary>A copy with other text and tool calls, keeping the role, id and images.</summary>
    public ChatMessage With(string content, IReadOnlyList<ModelRequestToolCall> toolCalls) =>
        new(Role, content, ToolCallId, Images, toolCalls);

    /// <summary>Characters of text sent to the model, including tool call names and arguments.</summary>
    public int TextLength => Content.Length + ToolCalls.Sum(call => call.Name.Length + call.Arguments.Length);

    /// <summary>The text with a line per tool call, for transcripts read outside the chat protocol.</summary>
    public string ContentWithToolCalls()
    {
        if (ToolCalls.Count == 0)
            return Content;

        var calls = string.Join('\n', ToolCalls.Select(call => $"Tool call: {call.Name} with arguments: {call.Arguments}"));
        return Content.Length == 0 ? calls : Content + "\n" + calls;
    }

    /// <summary>Approximate request size in characters, counting each image at a fixed estimate.</summary>
    public int ApproximateCharacters => TextLength + Images.Count * ChatImage.ApproximateCharacters;

    /// <summary>The text with a line per image, for displays and text-only copies of the message.</summary>
    public string ContentWithImageNotes(string note = "image")
    {
        if (Images.Count == 0)
            return Content;

        var notes = string.Join('\n', Images.Select(image => $"[{note}: {image.Describe()}]"));
        return string.IsNullOrEmpty(Content) ? notes : Content + "\n" + notes;
    }
}
