namespace sif.agent;

/// <summary>
/// The result of a tool call: text for the tool message, and any images the
/// tool produced, which are sent to the model in a following user message.
/// </summary>
internal sealed record ToolOutput(string Text, IReadOnlyList<ChatImage> Images)
{
    public ToolOutput(string text) : this(text, []) { }

    public static implicit operator ToolOutput(string text) => new(text);
}
