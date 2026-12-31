using Xunit;

namespace sif.agent.tests;

public sealed class SkillStoreTests
{
    [Theory]
    [InlineData("---\nname: x\ndescription: Do a thing.\n---\n# Title\nBody", "Do a thing.")]
    [InlineData("---\r\ndescription: \"Quoted: text\"\r\n---\r\nBody", "Quoted: text")]
    [InlineData("---\ndescription: >-\n  First line\n  second line\nname: x\n---\nBody", "First line second line")]
    [InlineData("---\nname: x\n---\n\n# Title\nBody", "Title")]
    [InlineData("---\ndescription:\n---", "")]
    [InlineData("# Release notes\nBody", "Release notes")]
    [InlineData("---\nnot closed", "---")]
    public void DescriptionComesFromFrontMatterOrFirstLine(string content, string expected)
    {
        Assert.Equal(expected, SkillStore.GetDescription(content));
    }

    [Fact]
    public void PromptListsSkillsWithoutTheirTextWhenTheModelCanRead()
    {
        SkillFile[] skills = [new("release", "/skills/release/SKILL.md", "---\ndescription: Write notes.\n---\nSecret body")];

        var listed = SkillStore.BuildSystemPrompt("Base", skills, canRead: true);
        Assert.StartsWith("Base", listed);
        Assert.Contains("- release (/skills/release/SKILL.md): Write notes.", listed);
        Assert.DoesNotContain("Secret body", listed);

        Assert.Contains("Secret body", SkillStore.BuildSystemPrompt("Base", skills, canRead: false));
    }

    [Fact]
    public void AllowReadingCoversTheSkillFolderOrSingleFileOnly()
    {
        // Outside the repository, which other tests allow reading for the whole test run.
        var root = Path.Combine(Path.GetPathRoot(AppContext.BaseDirectory)!, "skills-" + Guid.NewGuid().ToString("N"));
        SkillStore.AllowReading(
        [
            new("folder", Path.Combine(root, "folder", "SKILL.md"), "text"),
            new("single", Path.Combine(root, "single.md"), "text")
        ]);

        Assert.True(Allowed("folder/SKILL.md", FileAccessKind.Read));
        Assert.True(Allowed("folder/reference.md", FileAccessKind.Read));
        Assert.True(Allowed("single.md", FileAccessKind.Read));
        Assert.False(Allowed("other.md", FileAccessKind.Read));
        Assert.False(Allowed("folder/SKILL.md", FileAccessKind.Write));

        bool Allowed(string path, FileAccessKind kind) => FileAccessPolicy.IsGrantedForSession(Path.Combine(root, path), kind);
    }
}
