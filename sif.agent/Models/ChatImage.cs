namespace sif.agent;

/// <summary>
/// An image attached to a chat message. The data is kept as base64 so that
/// conversation history files stay plain JSON.
/// </summary>
internal sealed record ChatImage(string MediaType, string Base64Data, string Source, int Width = 0, int Height = 0)
{
    /// <summary>
    /// Rough request cost of one image, in characters, for context budgeting.
    /// Vision models typically spend on the order of a thousand tokens on an image.
    /// </summary>
    public const int ApproximateCharacters = 4000;

    public long ByteCount => Base64Data.Length / 4L * 3 -
        (Base64Data.EndsWith("==", StringComparison.Ordinal) ? 2 : Base64Data.EndsWith('=') ? 1 : 0);

    public string Describe()
    {
        var dimensions = Width > 0 && Height > 0 ? $", {Width}×{Height}" : "";
        return $"{Source} ({MediaType}{dimensions}, {Services.ImageFiles.FormatSize(ByteCount)})";
    }
}
