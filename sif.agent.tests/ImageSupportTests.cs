using System.ClientModel;
using System.Text.Json;
using sif.agent.Services;
using Xunit;

namespace sif.agent.tests;

public sealed class ImageSupportTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sif-images-" + Guid.NewGuid().ToString("N"));

    public ImageSupportTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    internal static byte[] Png(int width, int height)
    {
        var bytes = new byte[33];
        byte[] signature = [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 0x00, 0x00, 0x00, 0x0d, (byte)'I', (byte)'H', (byte)'D', (byte)'R'];
        signature.CopyTo(bytes, 0);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(16), width);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(20), height);
        bytes[24] = 8;
        bytes[25] = 6;
        return bytes;
    }

    private static byte[] Jpeg(int width, int height) =>
    [
        0xff, 0xd8,
        // APP0 (JFIF), 16 bytes long, which the reader must skip.
        0xff, 0xe0, 0x00, 0x10, (byte)'J', (byte)'F', (byte)'I', (byte)'F', 0x00, 0x01, 0x01, 0x00, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00,
        // SOF2 (progressive): length, precision, height, width, components.
        0xff, 0xc2, 0x00, 0x11, 0x08, (byte)(height >> 8), (byte)height, (byte)(width >> 8), (byte)width, 0x03,
        0x01, 0x22, 0x00, 0x02, 0x11, 0x01, 0x03, 0x11, 0x01,
        0xff, 0xd9,
    ];

    private static byte[] Gif(int width, int height) =>
        [.. "GIF89a"u8, (byte)width, (byte)(width >> 8), (byte)height, (byte)(height >> 8), 0x00, 0x00, 0x00];

    private static byte[] WebpLossless(int width, int height)
    {
        var bits = (uint)(width - 1) | (uint)(height - 1) << 14;
        return
        [
            .. "RIFF"u8, 0x00, 0x00, 0x00, 0x00, .. "WEBP"u8, .. "VP8L"u8, 0x00, 0x00, 0x00, 0x00,
            0x2f, (byte)bits, (byte)(bits >> 8), (byte)(bits >> 16), (byte)(bits >> 24), 0x00, 0x00, 0x00, 0x00, 0x00,
        ];
    }

    private static byte[] WebpExtended(int width, int height) =>
    [
        .. "RIFF"u8, 0x00, 0x00, 0x00, 0x00, .. "WEBP"u8, .. "VP8X"u8, 0x0a, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00,
        (byte)(width - 1), (byte)((width - 1) >> 8), (byte)((width - 1) >> 16),
        (byte)(height - 1), (byte)((height - 1) >> 8), (byte)((height - 1) >> 16),
    ];

    public static TheoryData<string, byte[], int, int> SupportedImages => new()
    {
        { "image/png", Png(1920, 1080), 1920, 1080 },
        { "image/jpeg", Jpeg(640, 480), 640, 480 },
        { "image/gif", Gif(300, 200), 300, 200 },
        { "image/webp", WebpLossless(1000, 700), 1000, 700 },
        { "image/webp", WebpExtended(4000, 3000), 4000, 3000 },
    };

    [Theory]
    [MemberData(nameof(SupportedImages))]
    public void IdentifiesSupportedImagesAndTheirSize(string mediaType, byte[] data, int width, int height)
    {
        Assert.True(ImageFiles.TryIdentify(data, out var actualType, out var actualWidth, out var actualHeight));
        Assert.Equal((mediaType, width, height), (actualType, actualWidth, actualHeight));
    }

    [Fact]
    public void RejectsTruncatedAndUnsupportedImages()
    {
        Assert.False(ImageFiles.TryIdentify(Png(10, 10)[..12], out _, out _, out _));
        Assert.False(ImageFiles.TryIdentify(Jpeg(10, 10)[..20], out _, out _, out _));
        Assert.False(ImageFiles.TryIdentify("BM some bitmap header"u8, out _, out _, out _));
        Assert.False(ImageFiles.TryIdentify("<svg xmlns=\"http://www.w3.org/2000/svg\"/>"u8, out _, out _, out _));
    }

    [Fact]
    public async Task ReadToolReturnsImageFilesAsImages()
    {
        var path = Path.Combine(_dir, "shot.png");
        var png = Png(800, 600);
        await File.WriteAllBytesAsync(path, png);

        var output = await ToolRegistry.ExecuteWithImagesAsync("read", JsonSerializer.Serialize(new { path }));

        Assert.StartsWith("Image file (.png, 800×600, 33 bytes)", output.Text);
        var image = Assert.Single(output.Images);
        Assert.Equal(("image/png", path, 800, 600), (image.MediaType, image.Source, image.Width, image.Height));
        Assert.Equal(png, Convert.FromBase64String(image.Base64Data));
    }

    [Fact]
    public async Task ReadToolFindsImagesByContentNotExtension()
    {
        var path = Path.Combine(_dir, "screenshot");
        await File.WriteAllBytesAsync(path, Jpeg(64, 32));

        var output = await ToolRegistry.ExecuteWithImagesAsync("read", JsonSerializer.Serialize(new { path }));

        Assert.Equal("image/jpeg", Assert.Single(output.Images).MediaType);
    }

    [Fact]
    public void RequestsSendImagesAsContentPartsOfUserMessages()
    {
        var image = new ChatImage("image/png", Convert.ToBase64String(Png(2, 2)), "a.png", 2, 2);
        var history = new List<ChatMessage>
        {
            new("system", "System"),
            new("user", "What is in this picture?", images: [image]),
        };

        var user = Assert.IsType<OpenAI.Chat.UserChatMessage>(AgentClient.ToRequestMessages(history, imagesAllowed: true)[1]);

        Assert.Equal(
            [OpenAI.Chat.ChatMessageContentPartKind.Text, OpenAI.Chat.ChatMessageContentPartKind.Image],
            user.Content.Select(part => part.Kind));
        Assert.Equal("image/png", user.Content[1].ImageBytesMediaType);
    }

    [Fact]
    public void RequestsLeaveOutOldImagesAndAllImagesWhenRefused()
    {
        var history = Enumerable.Range(0, AgentClient.MaxImagesPerRequest + 2)
            .Select(i => new ChatMessage("user", $"picture {i}", images: [new ChatImage("image/png", Convert.ToBase64String(Png(2, 2)), $"{i}.png", 2, 2)]))
            .ToList();

        static int CountImages(List<OpenAI.Chat.ChatMessage> messages) => messages
            .OfType<OpenAI.Chat.UserChatMessage>()
            .Sum(message => message.Content.Count(part => part.Kind == OpenAI.Chat.ChatMessageContentPartKind.Image));

        var allowed = AgentClient.ToRequestMessages(history, imagesAllowed: true);
        Assert.Equal(AgentClient.MaxImagesPerRequest, CountImages(allowed));
        Assert.Contains("[image not sent: 0.png", allowed[0].Content[0].Text);
        Assert.Equal(OpenAI.Chat.ChatMessageContentPartKind.Image, allowed[^1].Content[^1].Kind);

        Assert.Equal(0, CountImages(AgentClient.ToRequestMessages(history, imagesAllowed: false)));
    }

    [Theory]
    [InlineData("image input is not supported - hint: if this is unexpected, you may need to provide the mmproj")]
    [InlineData("The model `qwen` is not a multimodal model")]
    [InlineData("No endpoints found that support image input")]
    [InlineData("Failed to deserialize the JSON body: unknown variant `image_url`, expected `text`")]
    public void RecognizesProvidersRefusingImages(string message)
    {
        var ex = new ClientResultException(message);
        Assert.True(ChatResponseParsing.IsImageInputUnsupported(ex));
        Assert.False(ChatResponseParsing.IsTransientModelFailure(ex));
    }

    [Fact]
    public void DoesNotMistakeOtherErrorsForRefusedImages()
    {
        Assert.False(ChatResponseParsing.IsImageInputUnsupported(new ClientResultException("context length exceeded")));
    }

    [Fact]
    public void ConversationHistoryKeepsImagesAcrossResume()
    {
        var root = Path.Combine(_dir, "conversations");
        var image = new ChatImage("image/gif", Convert.ToBase64String(Gif(3, 4)), "clipboard", 3, 4);
        var store = ConversationStore.Create(root, null);
        store.Save([new ChatMessage("user", "Look", images: [image]), new ChatMessage("assistant", "A dot")]);

        Assert.True(ConversationStore.TryOpen(root, store.Session.Id, out _, out var history, out var error), error);

        Assert.Equal(image, Assert.Single(history![0].Images));
        Assert.Empty(history[1].Images);
    }

    [Fact]
    public void NormalizesPastedAndDroppedPaths()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.Equal(Path.Combine(home, "Pictures", "a b.png"), ImageAttachments.NormalizePath("'~/Pictures/a b.png'"));
        // On Windows this is a path on the current drive.
        Assert.Equal(Path.GetFullPath("/tmp/a b.png"), ImageAttachments.NormalizePath("file:///tmp/a%20b.png"));
    }

    [Fact]
    public void PrefersPngFromTheClipboard()
    {
        Assert.Equal("image/png", ImageAttachments.PickImageType("text/plain\nimage/jpeg\nimage/png\n"));
        Assert.Null(ImageAttachments.PickImageType("text/plain\nUTF8_STRING\n"));
    }
}
