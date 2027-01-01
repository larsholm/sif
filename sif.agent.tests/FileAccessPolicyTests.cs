using sif.agent;
using Xunit;

namespace sif.agent.tests;

public sealed class FileAccessPolicyTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sif-access-" + Guid.NewGuid().ToString("N"));
    private readonly string _workspace;
    private readonly string _outside;

    public FileAccessPolicyTests()
    {
        _workspace = Path.Combine(_root, "work");
        _outside = Path.Combine(_root, "elsewhere");
        Directory.CreateDirectory(_workspace);
        Directory.CreateDirectory(_outside);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private FileAccessAssessment Assess(string path, FileAccessKind kind, Func<string, FileAccessKind, bool>? isGranted = null) =>
        FileAccessPolicy.Assess(path, kind, _workspace, tempRoot: null, isGranted ?? ((_, _) => false));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PathsInsideTheWorkingDirectoryAreAllowed(bool write)
    {
        var kind = write ? FileAccessKind.Write : FileAccessKind.Read;
        Assert.False(Assess(Path.Combine(_workspace, "src", "Program.cs"), kind).RequiresApproval);
        Assert.False(Assess("relative/file.txt", kind).RequiresApproval);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PathsOutsideTheWorkingDirectoryNeedApproval(bool write)
    {
        var kind = write ? FileAccessKind.Write : FileAccessKind.Read;
        var assessment = Assess(Path.Combine(_outside, "secrets.txt"), kind);

        Assert.True(assessment.RequiresApproval);
        Assert.False(assessment.Protected);
        Assert.Contains("outside the working directory", assessment.Reason);
    }

    [Fact]
    public void ParentTraversalIsResolvedBeforeChecking()
    {
        Assert.True(Assess("../elsewhere/file.txt", FileAccessKind.Write).RequiresApproval);
        Assert.False(Assess("sub/../file.txt", FileAccessKind.Write).RequiresApproval);
    }

    [Fact]
    public void SiblingDirectoryWithSharedPrefixIsOutside()
    {
        var sibling = _workspace + "-other";
        Directory.CreateDirectory(sibling);

        Assert.True(Assess(Path.Combine(sibling, "file.txt"), FileAccessKind.Read).RequiresApproval);
    }

    [Fact]
    public void TempDirectoryIsAllowed()
    {
        var assessment = FileAccessPolicy.Assess(
            Path.Combine(_outside, "scratch.txt"), FileAccessKind.Write, _workspace, tempRoot: _outside, (_, _) => false);

        Assert.False(assessment.RequiresApproval);
    }

    [Fact]
    public void WritesIntoGitDirectoryAlwaysNeedApproval()
    {
        var hook = Path.Combine(_workspace, ".git", "hooks", "pre-commit");

        var write = Assess(hook, FileAccessKind.Write, isGranted: (_, _) => true);
        Assert.True(write.RequiresApproval);
        Assert.True(write.Protected);

        Assert.False(Assess(hook, FileAccessKind.Read).RequiresApproval);
        Assert.False(Assess(Path.Combine(_workspace, ".gitignore"), FileAccessKind.Write).RequiresApproval);
    }

    [Fact]
    public void GrantedDirectoriesAreAllowed()
    {
        var path = Path.Combine(_outside, "file.txt");
        var granted = FileAccessPolicy.ResolveRealPath(_outside);

        var assessment = Assess(path, FileAccessKind.Read,
            isGranted: (resolved, _) => FileAccessPolicy.IsUnder(resolved, granted));

        Assert.False(assessment.RequiresApproval);
    }

    [Fact]
    public void SymlinkedDirectoryLeadingOutsideNeedsApproval()
    {
        if (OperatingSystem.IsWindows())
            return; // Creating symlinks needs developer mode or admin rights on Windows.

        Directory.CreateSymbolicLink(Path.Combine(_workspace, "link"), _outside);

        var assessment = Assess(Path.Combine(_workspace, "link", "file.txt"), FileAccessKind.Write);

        Assert.True(assessment.RequiresApproval);
        Assert.Contains("resolves to", assessment.Reason);
    }

    [Fact]
    public void DanglingSymlinkToOutsideNeedsApproval()
    {
        if (OperatingSystem.IsWindows())
            return;

        // Writing through the link would create the outside file.
        File.CreateSymbolicLink(Path.Combine(_workspace, "dangling"), Path.Combine(_outside, "created-by-write"));

        Assert.True(Assess(Path.Combine(_workspace, "dangling"), FileAccessKind.Write).RequiresApproval);
    }

    [Fact]
    public void SymlinkToGitDirectoryIsProtected()
    {
        if (OperatingSystem.IsWindows())
            return;

        Directory.CreateDirectory(Path.Combine(_workspace, ".git", "hooks"));
        Directory.CreateSymbolicLink(Path.Combine(_workspace, "hooks"), Path.Combine(_workspace, ".git", "hooks"));

        Assert.True(Assess(Path.Combine(_workspace, "hooks", "pre-commit"), FileAccessKind.Write).Protected);
    }

    [Fact]
    public async Task WriteToolIsDeniedWithoutAnInteractiveTerminal()
    {
        if (!Console.IsInputRedirected && !Console.IsOutputRedirected)
            return; // A real terminal would show the prompt.

        var hook = Path.Combine(_root, ".git", "hooks", "pre-commit");
        var result = await ToolRegistry.ExecuteAsync(
            "write",
            System.Text.Json.JsonSerializer.Serialize(new { path = hook, content = "echo pwned" }));

        Assert.StartsWith("Error: The user did not allow write", result);
        Assert.False(File.Exists(hook));
    }
}
