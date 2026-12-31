using System.Security;
using sif.agent.Services;

namespace sif.agent;

/// <summary>
/// Runs the hub in the background as a service of the user: systemd on Linux, launchd on
/// macOS. It needs no root access.
/// </summary>
internal static class HubService
{
    private const string UnitName = "sif-hub.service";
    private const string LaunchdLabel = "sif.hub";

    public static bool IsSupported => OperatingSystem.IsLinux() || OperatingSystem.IsMacOS();

    public static bool IsInstalled => IsSupported && File.Exists(DefinitionPath);

    private static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public static string DefinitionPath => OperatingSystem.IsMacOS()
        ? Path.Combine(Home, "Library", "LaunchAgents", $"{LaunchdLabel}.plist")
        : Path.Combine(
            Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } config ? config : Path.Combine(Home, ".config"),
            "systemd", "user", UnitName);

    /// <summary>Installs and starts the service, replacing an earlier one. Returns an error message, or null.</summary>
    public static async Task<string?> InstallAsync(IReadOnlyList<string> hubArguments)
    {
        string[] command = [.. SifCommand(), "hub", "run", "--service", .. hubArguments];
        var dotnetRoot = HubProgram.DotnetRoot;
        Directory.CreateDirectory(Path.GetDirectoryName(DefinitionPath)!);

        if (OperatingSystem.IsMacOS())
        {
            await File.WriteAllTextAsync(DefinitionPath, BuildLaunchdPlist(command, dotnetRoot, Path.Combine(Home, ".sif", "hub", "hub.log")));
            _ = await AgentApp.RunProcessAsync("launchctl", ["bootout", await LaunchdDomainAsync() + "/" + LaunchdLabel]);
            return await RunAsync("launchctl", "bootstrap", await LaunchdDomainAsync(), DefinitionPath);
        }

        await File.WriteAllTextAsync(DefinitionPath, BuildSystemdUnit(command, dotnetRoot));
        return await RunAsync("systemctl", "--user", "daemon-reload") ??
               await RunAsync("systemctl", "--user", "enable", UnitName) ??
               await RunAsync("systemctl", "--user", "restart", UnitName);
    }

    /// <summary>
    /// Lets the service run while the user is not logged in. Only systemd needs this.
    /// Returns an error message, or null.
    /// </summary>
    public static async Task<string?> KeepRunningAfterLogoutAsync() =>
        OperatingSystem.IsLinux() ? await RunAsync("loginctl", "enable-linger") : null;

    public static async Task<string?> UninstallAsync()
    {
        var error = OperatingSystem.IsMacOS()
            ? await RunAsync("launchctl", "bootout", await LaunchdDomainAsync() + "/" + LaunchdLabel)
            : await RunAsync("systemctl", "--user", "disable", "--now", UnitName);
        File.Delete(DefinitionPath);
        if (OperatingSystem.IsLinux())
            _ = await RunAsync("systemctl", "--user", "daemon-reload");
        return error;
    }

    public static string LogCommand => OperatingSystem.IsMacOS()
        ? "tail ~/.sif/hub/hub.log"
        : $"journalctl --user -u {UnitName}";

    internal static string BuildSystemdUnit(IReadOnlyList<string> command, string dotnetRoot) => $"""
        [Unit]
        Description=sif hub
        StartLimitIntervalSec=0

        [Service]
        Environment={QuoteSystemd($"DOTNET_ROOT={dotnetRoot}")}
        ExecStart={string.Join(' ', command.Select(QuoteSystemdArgument))}
        Restart=always
        RestartSec=5

        [Install]
        WantedBy=default.target

        """;

    internal static string BuildLaunchdPlist(IReadOnlyList<string> command, string dotnetRoot, string logPath) => $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
        <plist version="1.0">
        <dict>
          <key>Label</key><string>{LaunchdLabel}</string>
          <key>ProgramArguments</key>
          <array>{string.Concat(command.Select(argument => $"<string>{SecurityElement.Escape(argument)}</string>"))}</array>
          <key>EnvironmentVariables</key>
          <dict><key>DOTNET_ROOT</key><string>{SecurityElement.Escape(dotnetRoot)}</string></dict>
          <key>RunAtLoad</key><true/>
          <key>KeepAlive</key><true/>
          <key>StandardOutPath</key><string>{SecurityElement.Escape(logPath)}</string>
          <key>StandardErrorPath</key><string>{SecurityElement.Escape(logPath)}</string>
        </dict>
        </plist>

        """;

    // systemd expands % everywhere, and $ in commands.
    private static string QuoteSystemd(string value) =>
        "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("%", "%%") + "\"";

    private static string QuoteSystemdArgument(string value) => QuoteSystemd(value).Replace("$", "$$");

    /// <summary>
    /// How to start sif. The installed command keeps its path when sif is updated, unlike the
    /// versioned folder that this program itself runs from.
    /// </summary>
    private static string[] SifCommand()
    {
        var process = Environment.ProcessPath ?? "sif";
        return Path.GetFileNameWithoutExtension(process).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            ? [process, typeof(HubService).Assembly.Location]
            : [process];
    }

    private static async Task<string> LaunchdDomainAsync() =>
        "gui/" + (await AgentApp.RunProcessAsync("id", ["-u"])).Output.Trim();

    private static async Task<string?> RunAsync(string fileName, params string[] arguments)
    {
        try
        {
            var (exitCode, output, error) = await AgentApp.RunProcessAsync(fileName, arguments);
            if (exitCode == 0)
                return null;
            var message = $"{error}\n{output}".Trim();
            return message.Length > 0 ? message : $"{fileName} failed with exit code {exitCode}.";
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            return $"{fileName}: {ex.Message}";
        }
    }
}
