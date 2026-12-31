using System.Diagnostics;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace sif.agent.Services;

/// <summary>
/// Where this copy of sif was installed from, as stamped into the assembly at
/// build time (see the SifInstall* properties in sif.agent.csproj). NuGet
/// builds come from CI; source builds come from install.sh / install.ps1,
/// which record the GitHub repository, ref and commit they built. A plain
/// developer build has no origin and is never offered updates.
/// </summary>
internal sealed record InstallInfo(string? Origin, string Version, string? Repo, string? Ref, string? Commit)
{
    public const string NuGetOrigin = "nuget";
    public const string SourceOrigin = "source";

    public bool IsNuGet => string.Equals(Origin, NuGetOrigin, StringComparison.OrdinalIgnoreCase);
    public bool IsSource => string.Equals(Origin, SourceOrigin, StringComparison.OrdinalIgnoreCase)
                            && !string.IsNullOrWhiteSpace(Repo) && !string.IsNullOrWhiteSpace(Ref);

    public string Describe() => IsSource
        ? $"{Version} ({Ref}@{ShortCommit(Commit)})"
        : Version;

    public static string ShortCommit(string? commit)
        => string.IsNullOrEmpty(commit) ? "unknown" : commit[..Math.Min(7, commit.Length)];

    public static InstallInfo FromAssembly(Assembly? assembly = null)
    {
        assembly ??= typeof(InstallInfo).Assembly;
        var metadata = assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Where(a => !string.IsNullOrWhiteSpace(a.Value))
            .GroupBy(a => a.Key)
            .ToDictionary(g => g.Key, g => g.Last().Value!);

        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                            ?? assembly.GetName().Version?.ToString()
                            ?? "0.0.0";
        var version = informational.Split('+')[0];

        return new InstallInfo(
            metadata.GetValueOrDefault("SifInstallOrigin"),
            version,
            metadata.GetValueOrDefault("SifSourceRepo"),
            metadata.GetValueOrDefault("SifSourceRef"),
            metadata.GetValueOrDefault("SifSourceCommit"));
    }
}

internal sealed record UpdateAvailability(string LatestDisplay, string LatestId);

/// <summary>A running sif process. The start time is null when the process cannot be inspected.</summary>
internal sealed record RunningSif(int ProcessId, DateTime? StartedAt);

/// <summary>
/// Checks the install origin for a newer build and applies updates.
/// </summary>
internal static class UpdateChecker
{
    public const string PackageId = "sif.agent";
    private const string NuGetFlatContainer = "https://api.nuget.org/v3-flatcontainer/sif.agent/index.json";
    private static readonly TimeSpan CheckInterval = TimeSpan.FromHours(24);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(3);

    private static string StatePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".sif", "update-check.json");

    private sealed record CheckState(DateTimeOffset CheckedAt, string? CurrentId, string? LatestId, string? LatestDisplay);

    /// <summary>
    /// Returns a newer build if the origin has one. Results are cached for a
    /// day so startup does not hit the network every time; <paramref name="force"/>
    /// bypasses the cache. Network failures return null.
    /// </summary>
    public static async Task<UpdateAvailability?> CheckAsync(InstallInfo install, bool force, CancellationToken ct = default)
    {
        var currentId = CurrentId(install);
        if (currentId is null)
            return null;

        if (!force && TryReadState() is { } state &&
            state.CurrentId == currentId &&
            DateTimeOffset.UtcNow - state.CheckedAt < CheckInterval)
        {
            return state.LatestId is not null && state.LatestDisplay is not null
                ? new UpdateAvailability(state.LatestDisplay, state.LatestId)
                : null;
        }

        UpdateAvailability? result;
        try
        {
            using var http = new HttpClient { Timeout = RequestTimeout };
            http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("sif", "1.0"));
            result = install.IsNuGet
                ? await CheckNuGetAsync(http, install.Version, ct)
                : await CheckGitHubAsync(http, install, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException
                                       or InvalidOperationException or KeyNotFoundException)
        {
            // Offline or rate-limited: an update check must never get in the way of starting.
            return null;
        }

        TryWriteState(new CheckState(DateTimeOffset.UtcNow, currentId, result?.LatestId, result?.LatestDisplay));
        return result;
    }

    private static string? CurrentId(InstallInfo install)
    {
        if (install.IsNuGet)
            return "nuget:" + install.Version;
        if (install.IsSource && !string.IsNullOrWhiteSpace(install.Commit) && TryParseGitHubRepo(install.Repo!, out _, out _))
            return "source:" + install.Commit;
        return null;
    }

    private static async Task<UpdateAvailability?> CheckNuGetAsync(HttpClient http, string currentVersion, CancellationToken ct)
    {
        using var stream = await http.GetStreamAsync(NuGetFlatContainer, ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        var versions = doc.RootElement.GetProperty("versions").EnumerateArray()
            .Select(v => v.GetString())
            .OfType<string>();

        var latest = PickNewerStableVersion(currentVersion, versions);
        return latest is null ? null : new UpdateAvailability(latest, latest);
    }

    private static async Task<UpdateAvailability?> CheckGitHubAsync(HttpClient http, InstallInfo install, CancellationToken ct)
    {
        TryParseGitHubRepo(install.Repo!, out var owner, out var repo);
        var url = $"https://api.github.com/repos/{owner}/{repo}/commits/{Uri.EscapeDataString(install.Ref!)}";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github.sha"));
        using var response = await http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        var latest = (await response.Content.ReadAsStringAsync(ct)).Trim();

        if (!Regex.IsMatch(latest, "^[0-9a-f]{40}$") ||
            string.Equals(latest, install.Commit, StringComparison.OrdinalIgnoreCase))
            return null;

        return new UpdateAvailability($"{install.Ref}@{InstallInfo.ShortCommit(latest)}", latest);
    }

    /// <summary>
    /// The highest stable version above <paramref name="current"/>, or null.
    /// Pre-release versions are ignored.
    /// </summary>
    internal static string? PickNewerStableVersion(string current, IEnumerable<string> available)
    {
        if (!TryParseVersion(current, out var currentVersion))
            return null;

        return available
            .Select(v => (Text: v, Ok: TryParseVersion(v, out var parsed), Parsed: parsed))
            .Where(v => v.Ok && v.Parsed > currentVersion)
            .OrderByDescending(v => v.Parsed)
            .Select(v => v.Text)
            .FirstOrDefault();
    }

    internal static bool TryParseVersion(string text, out Version version)
    {
        version = new Version(0, 0);
        if (string.IsNullOrWhiteSpace(text) || text.Contains('-'))
            return false;

        var core = text.Split('+')[0];
        if (!Version.TryParse(core, out var parsed))
            return false;

        // Normalise missing parts to zero so 1.2 == 1.2.0 == 1.2.0.0.
        version = new Version(parsed.Major, parsed.Minor, Math.Max(parsed.Build, 0), Math.Max(parsed.Revision, 0));
        return true;
    }

    internal static bool TryParseGitHubRepo(string repoUrl, out string owner, out string repo)
    {
        owner = repo = "";
        var match = Regex.Match(repoUrl.Trim(), @"^https://github\.com/([A-Za-z0-9_.-]+)/([A-Za-z0-9_.-]+?)(?:\.git)?/?$");
        if (!match.Success)
            return false;
        owner = match.Groups[1].Value;
        repo = match.Groups[2].Value;
        return true;
    }

    private static string GlobalToolPath
    {
        get
        {
            var home = Environment.GetEnvironmentVariable("DOTNET_CLI_HOME") is { Length: > 0 } cliHome
                ? cliHome
                : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.Combine(home, ".dotnet", "tools", "sif.exe");
        }
    }

    /// <summary>
    /// Other running copies of the installed tool, including a hub started with
    /// `sif hub run`. Only Windows refuses to replace files that are in use, so
    /// the list is empty elsewhere.
    /// </summary>
    public static IReadOnlyList<RunningSif> FindBlockingSessions()
        => OperatingSystem.IsWindows() ? FindOtherProcesses(GlobalToolPath, Environment.ProcessId) : [];

    internal static IReadOnlyList<RunningSif> FindOtherProcesses(string executablePath, int ownProcessId)
    {
        using var self = Process.GetCurrentProcess();
        var found = new List<RunningSif>();
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(executablePath)))
        {
            using (process)
            {
                try
                {
                    if (process.Id == ownProcessId)
                        continue;

                    if (TryGetExecutablePath(process) is { } path)
                    {
                        if (string.Equals(path, Path.GetFullPath(executablePath), StringComparison.OrdinalIgnoreCase))
                            found.Add(new RunningSif(process.Id, process.StartTime));
                    }
                    else if (process.SessionId == self.SessionId)
                    {
                        // Unreadable but on this desktop: most likely sif in an elevated terminal.
                        found.Add(new RunningSif(process.Id, null));
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    // It exited while we were looking, so it no longer holds any files.
                }
            }
        }

        return found;
    }

    private static string? TryGetExecutablePath(Process process)
    {
        try
        {
            return process.MainModule?.FileName;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Starts the update in a child process that first waits for this process
    /// to exit: on Windows the running tool holds its own files open, so they
    /// cannot be replaced while sif is still running. The caller must exit
    /// promptly after this returns true.
    /// </summary>
    public static bool StartUpdateAfterExit(InstallInfo install, string? nugetSource)
    {
        var pid = Environment.ProcessId;
        var isWindows = OperatingSystem.IsWindows();
        string script;

        if (install.IsSource)
        {
            TryParseGitHubRepo(install.Repo!, out var owner, out var repo);
            var scriptName = isWindows ? "install.ps1" : "install.sh";
            var scriptUrl = $"https://raw.githubusercontent.com/{owner}/{repo}/{install.Ref}/{scriptName}";
            Environment.SetEnvironmentVariable("SIF_INSTALL_REPO", install.Repo);
            Environment.SetEnvironmentVariable("SIF_INSTALL_REF", install.Ref);
            script = isWindows
                ? $"irm '{PsQuote(scriptUrl)}' | iex"
                : $"curl -fsSL '{ShQuote(scriptUrl)}' | bash";
        }
        else
        {
            var sourceArg = string.IsNullOrWhiteSpace(nugetSource)
                ? ""
                : isWindows ? $" --add-source '{PsQuote(nugetSource)}'" : $" --add-source '{ShQuote(nugetSource)}'";
            script = $"dotnet tool update --global {PackageId}{sourceArg}";
        }

        var psi = new ProcessStartInfo { UseShellExecute = false };
        if (isWindows)
        {
            psi.FileName = "powershell";
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-ExecutionPolicy");
            psi.ArgumentList.Add("Bypass");
            psi.ArgumentList.Add("-Command");
            psi.ArgumentList.Add(
                $"try {{ Wait-Process -Id {pid} -ErrorAction SilentlyContinue }} catch {{}}; " +
                $"Write-Host ''; Write-Host 'Updating sif...'; {script}; " +
                "if ($?) { Write-Host 'sif updated. Run sif to start.' } else { Write-Host 'sif update failed.' }");
        }
        else
        {
            psi.FileName = "bash";
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(
                $"while kill -0 {pid} 2>/dev/null; do sleep 0.2; done; " +
                $"echo; echo 'Updating sif...'; if {script}; then echo 'sif updated. Run sif to start.'; else echo 'sif update failed.'; fi");
        }

        try
        {
            return Process.Start(psi) is not null;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static string PsQuote(string value) => value.Replace("'", "''");
    private static string ShQuote(string value) => value.Replace("'", "'\\''");

    private static CheckState? TryReadState()
    {
        try
        {
            return File.Exists(StatePath)
                ? JsonSerializer.Deserialize<CheckState>(File.ReadAllText(StatePath))
                : null;
        }
        catch
        {
            return null;
        }
    }

    private static void TryWriteState(CheckState state)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(StatePath)!);
            File.WriteAllText(StatePath, JsonSerializer.Serialize(state));
        }
        catch
        {
            // The cache only saves network calls; failing to write it is harmless.
        }
    }
}
