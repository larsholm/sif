namespace sif.agent;

/// <summary>
/// Represents a chat message in the conversation.
/// </summary>
internal class ChatMessage
{
    public string Role { get; }
    public string Content { get; }
    public string? ToolCallId { get; }

    /// <summary>Images sent with the message. Only user messages carry images to the model.</summary>
    public IReadOnlyList<ChatImage> Images { get; }

    public ChatMessage(string role, string content, string? toolCallId = null, IReadOnlyList<ChatImage>? images = null)
    {
        Role = role.ToLowerInvariant();
        Content = content;
        ToolCallId = toolCallId;
        Images = images ?? [];
    }

    /// <summary>Approximate request size in characters, counting each image at a fixed estimate.</summary>
    public int ApproximateCharacters => Content.Length + Images.Count * ChatImage.ApproximateCharacters;

    /// <summary>The text with a line per image, for displays and text-only copies of the message.</summary>
    public string ContentWithImageNotes(string note = "image")
    {
        if (Images.Count == 0)
            return Content;

        var notes = string.Join('\n', Images.Select(image => $"[{note}: {image.Describe()}]"));
        return string.IsNullOrEmpty(Content) ? notes : Content + "\n" + notes;
    }
}
