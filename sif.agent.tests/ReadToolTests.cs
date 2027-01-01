using System.Text;
using System.Text.Json;
using sif.agent;
using Xunit;

namespace sif.agent.tests;

public sealed class ReadToolTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sif-read-" + Guid.NewGuid().ToString("N"));

    public ReadToolTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static Task<string> Read(string path, int? skiplines = null, int? limit = null) =>
        ToolRegistry.ExecuteAsync("read", JsonSerializer.Serialize(new { path, skiplines, limit }));

    [Theory]
    [InlineData("LICENSE")]
    [InlineData("Component.tsx")]
    [InlineData("Page.razor")]
    [InlineData("Directory.Build.props")]
    [InlineData("script")]
    public async Task ReadsTextFilesWhateverTheirExtension(string name)
    {
        var path = Path.Combine(_dir, name);
        await File.WriteAllTextAsync(path, "line one\nline two\n");

        Assert.Equal("line one\nline two", await Read(path));
    }

    [Fact]
    public async Task ReportsBinaryFiles()
    {
        var path = Path.Combine(_dir, "image.png");
        await File.WriteAllBytesAsync(path, [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 0x00, 0x00, 0x00, 0x0d]);

        Assert.Equal("Binary file (.png, 12 bytes)", await Read(path));
    }

    [Fact]
    public async Task ReportsBinaryFilesWithoutNulBytes()
    {
        var path = Path.Combine(_dir, "blob");
        await File.WriteAllBytesAsync(path, Enumerable.Range(0, 200).Select(i => (byte)(1 + i % 6)).ToArray());

        Assert.Equal("Binary file (no extension, 200 bytes)", await Read(path));
    }

    [Fact]
    public async Task ReadsUtf16Text()
    {
        var path = Path.Combine(_dir, "utf16.txt");
        await File.WriteAllTextAsync(path, "hello\nworld", new UnicodeEncoding(bigEndian: false, byteOrderMark: true));

        Assert.Equal("hello\nworld", await Read(path));
    }

    [Fact]
    public async Task ReportsHowManyLinesRemain()
    {
        var path = Path.Combine(_dir, "long.txt");
        await File.WriteAllLinesAsync(path, Enumerable.Range(1, 10).Select(i => $"line {i}"));

        var result = await Read(path, skiplines: 2, limit: 3);

        Assert.Equal("line 3\nline 4\nline 5\n... (5 more lines; pass skiplines=5 to continue)", result);
    }

    [Fact]
    public async Task SkippingPastTheEndSaysSo()
    {
        var path = Path.Combine(_dir, "short.txt");
        await File.WriteAllLinesAsync(path, ["a", "b"]);

        Assert.Equal("(the file has 2 lines; skiplines=5 is past the end)", await Read(path, skiplines: 5));
    }

    [Fact]
    public async Task ReportsEmptyFilesAndDirectories()
    {
        var path = Path.Combine(_dir, "empty.txt");
        await File.WriteAllTextAsync(path, "");

        Assert.Equal("(empty file)", await Read(path));
        Assert.StartsWith("Error: ", await Read(_dir));
        Assert.Contains("is a directory", await Read(_dir));
    }
}
