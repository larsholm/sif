using sif.agent.Services;
using Xunit;

namespace sif.agent.tests;

public sealed class UpdateCheckerTests
{
    [Fact]
    public void PicksHighestNewerStableVersion()
    {
        var latest = UpdateChecker.PickNewerStableVersion(
            "2026.5.16.2",
            ["2026.5.16.1", "2026.5.16.2", "2026.10.27", "2026.12.1.5", "2027.1.1-preview.1"]);

        Assert.Equal("2026.12.1.5", latest);
    }

    [Fact]
    public void ReturnsNullWhenAlreadyLatest()
    {
        Assert.Null(UpdateChecker.PickNewerStableVersion("2026.10.27", ["2026.5.16.2", "2026.10.27.0"]));
    }

    [Fact]
    public void ComparesNormalisedVersions()
    {
        // NuGet normalises 2026.01.05 to 2026.1.5; both must compare equal.
        Assert.Null(UpdateChecker.PickNewerStableVersion("2026.01.05", ["2026.1.5"]));
        Assert.Equal("1.0.1", UpdateChecker.PickNewerStableVersion("1.0", ["1.0.1"]));
    }

    [Fact]
    public void IgnoresUnparseableCurrentVersion()
    {
        Assert.Null(UpdateChecker.PickNewerStableVersion("1.0.0-dev", ["2.0.0"]));
    }

    [Theory]
    [InlineData("https://github.com/larsholm/sif", "larsholm", "sif")]
    [InlineData("https://github.com/larsholm/sif/", "larsholm", "sif")]
    [InlineData("https://github.com/larsholm/sif.git", "larsholm", "sif")]
    public void ParsesGitHubRepoUrls(string url, string owner, string repo)
    {
        Assert.True(UpdateChecker.TryParseGitHubRepo(url, out var parsedOwner, out var parsedRepo));
        Assert.Equal(owner, parsedOwner);
        Assert.Equal(repo, parsedRepo);
    }

    [Theory]
    [InlineData("https://gitlab.com/larsholm/sif")]
    [InlineData("https://github.com/larsholm")]
    [InlineData("https://github.com/larsholm/sif/tree/main")]
    public void RejectsNonGitHubRepoUrls(string url)
    {
        Assert.False(UpdateChecker.TryParseGitHubRepo(url, out _, out _));
    }

    [Fact]
    public void SourceInstallNeedsRepoAndRef()
    {
        Assert.True(new InstallInfo("source", "1.0", "https://github.com/a/b", "main", "abc").IsSource);
        Assert.False(new InstallInfo("source", "1.0", null, "main", "abc").IsSource);
        Assert.False(new InstallInfo(null, "1.0", null, null, null).IsNuGet);
    }

    [Fact]
    public void FindsProcessesStartedFromTheSameExecutable()
    {
        var found = UpdateChecker.FindOtherProcesses(Environment.ProcessPath!, ownProcessId: -1);

        Assert.Contains(found, p => p.ProcessId == Environment.ProcessId && p.StartedAt is not null);
    }

    [Fact]
    public void IgnoresOwnProcess()
    {
        var found = UpdateChecker.FindOtherProcesses(Environment.ProcessPath!, Environment.ProcessId);

        Assert.DoesNotContain(found, p => p.ProcessId == Environment.ProcessId);
    }

    [Fact]
    public void IgnoresSameNamedProcessFromAnotherFolder()
    {
        var elsewhere = Path.Combine(Path.GetTempPath(), "elsewhere", Path.GetFileName(Environment.ProcessPath!));

        var found = UpdateChecker.FindOtherProcesses(elsewhere, ownProcessId: -1);

        Assert.DoesNotContain(found, p => p.ProcessId == Environment.ProcessId);
    }

    [Fact]
    public void DeveloperBuildHasNoOrigin()
    {
        // Use the test assembly: it never carries SifInstallOrigin metadata,
        // whereas sif.agent itself is stamped "nuget" when CI builds it.
        var install = InstallInfo.FromAssembly(typeof(UpdateCheckerTests).Assembly);

        Assert.False(install.IsNuGet);
        Assert.False(install.IsSource);
    }
}
