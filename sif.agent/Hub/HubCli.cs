using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Spectre.Console;
using sif.hub;

namespace sif.agent;

/// <summary>The <c>sif hub</c> commands: run a hub on this machine, or join one.</summary>
internal static class HubCli
{
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(15);

    private static string PasswordPath => HubFiles.PasswordPath(HubFiles.DefaultDataDirectory);
    private static string AdminPath => HubFiles.AdminPath(HubFiles.DefaultDataDirectory);

    public static async Task<int> RunAsync(string[] args)
    {
        var rest = args.Skip(1).ToArray();
        switch (args.FirstOrDefault()?.ToLowerInvariant())
        {
            case null or "help" or "-h" or "--help":
                ShowHelp();
                return 0;
            case "install":
                return await InstallAsync(rest);
            case "uninstall" or "remove":
                return await UninstallAsync();
            case "run":
                return await RunHubAsync(rest);
            case "password":
                return SetPassword() ? 0 : 1;
            case "pair":
                return await PairAsync();
            case "join":
                return await JoinAsync(rest);
            case "leave":
                return Leave();
            case "status":
                return await ShowStatusAsync();
            case var unknown:
                AnsiConsole.MarkupLine($"[yellow]Unknown hub command: {unknown.EscapeMarkup()}[/]");
                ShowHelp();
                return 1;
        }
    }

    private static void ShowHelp()
    {
        AnsiConsole.MarkupLine("[bold]sif hub[/] - Follow and steer your sif chats from a browser");
        AnsiConsole.MarkupLine("\nOn the machine that runs the hub:");
        AnsiConsole.MarkupLine("  [bold]install[/]    Set a password and run the hub in the background");
        AnsiConsole.MarkupLine("  [bold]run[/]        Run the hub in this terminal instead");
        AnsiConsole.MarkupLine("  [bold]pair[/]       Show a one-time code that lets another machine join");
        AnsiConsole.MarkupLine("  [bold]password[/]   Change the password; this logs out every browser");
        AnsiConsole.MarkupLine("  [bold]uninstall[/]  Stop the hub and remove the service");
        AnsiConsole.MarkupLine("\nOn your other machines:");
        AnsiConsole.MarkupLine("  [bold]join[/] [[address]] [[code]]  Report the chats on this machine to a hub");
        AnsiConsole.MarkupLine("  [bold]leave[/]      Stop reporting them");
        AnsiConsole.MarkupLine("  [bold]status[/]     Show the hub this machine reports to");
        AnsiConsole.MarkupLine($"\ninstall and run accept [bold]--port[/] <port> (default {HubProtocol.DefaultPort}) and [bold]--name[/] <name>.");
    }

    private static async Task<int> InstallAsync(string[] args)
    {
        if (!HubService.IsSupported)
        {
            AnsiConsole.MarkupLine("[yellow]Installing the hub as a service works on Linux and macOS. Here, keep `sif hub run` open in a terminal.[/]");
            return 1;
        }

        if (!CanRun(args) || !EnsurePassword())
            return 1;

        // The running hub rewrites this file, which is how to tell that the new one is up.
        File.Delete(AdminPath);
        if (await HubService.InstallAsync(args) is { } error)
        {
            AnsiConsole.MarkupLine($"[red]Could not start the hub service:[/] {error.EscapeMarkup()}");
            AnsiConsole.MarkupLine("[dim]`sif hub run` runs the hub in a terminal instead.[/]");
            return 1;
        }

        if (await WaitForHubAsync(CancellationToken.None) is not { } admin)
        {
            AnsiConsole.MarkupLine($"[red]The hub did not start.[/] See `{HubService.LogCommand.EscapeMarkup()}`.");
            return 1;
        }

        AnsiConsole.MarkupLine("[green]The hub is running[/] and starts with this machine.");
        if (await HubService.KeepRunningAfterLogoutAsync() is { } lingerError)
        {
            AnsiConsole.MarkupLine($"[yellow]It stops when you log out:[/] {lingerError.EscapeMarkup()}");
            AnsiConsole.MarkupLine("[dim]Run `sudo loginctl enable-linger $USER` to keep it running.[/]");
        }

        await JoinOwnHubAsync(admin);
        await ShowAccessAsync(admin.Port);
        return 0;
    }

    private static async Task<int> UninstallAsync()
    {
        if (!HubService.IsInstalled)
        {
            AnsiConsole.MarkupLine("[yellow]The hub is not installed as a service on this machine.[/]");
            return 1;
        }

        await RemoveServiceAsync();
        AnsiConsole.MarkupLine($"[dim]Its password, certificate and list of machines are still in {HubFiles.DefaultDataDirectory.EscapeMarkup()}.[/]");
        return 0;
    }

    /// <summary>Stops and removes the service. Also part of uninstalling sif itself.</summary>
    internal static async Task RemoveServiceAsync()
    {
        if (await HubService.UninstallAsync() is { } error)
            AnsiConsole.MarkupLine($"[yellow]Warning:[/] {error.EscapeMarkup()}");

        // This machine's chats would go on looking for the hub that just went away.
        if (HubFiles.TryReadJson<HubLinkInfo>(HubFiles.DefaultLinkPath) is { } link && IsOwnHub(link))
            File.Delete(HubFiles.DefaultLinkPath);
        AnsiConsole.MarkupLine("[green]Hub service removed.[/]");
    }

    private static async Task<int> RunHubAsync(string[] args)
    {
        var isService = args.Contains("--service");
        if (!CanRun(args) || (!isService && !EnsurePassword()))
            return 1;

        // Ctrl+C reaches the hub too. Stay until it has closed its connections.
        Console.CancelKeyPress += (_, e) => e.Cancel = true;
        File.Delete(AdminPath);
        using var hub = HubProgram.Start(args);
        if (!isService)
        {
            using var exited = new CancellationTokenSource();
            var starting = WaitForHubAsync(exited.Token);
            if (await Task.WhenAny(starting, hub.WaitForExitAsync()) == starting && await starting is { } admin)
            {
                await JoinOwnHubAsync(admin);
                await ShowAccessAsync(admin.Port);
                AnsiConsole.MarkupLine("[dim]Press Ctrl+C to stop the hub.[/]");
            }

            await exited.CancelAsync();
        }

        await hub.WaitForExitAsync();
        return hub.ExitCode;
    }

    private static bool CanRun(string[] args)
    {
        for (var i = 0; i < args.Length; i++)
        {
            var isValid = args[i] switch
            {
                "--service" => true,
                "--port" => int.TryParse(args.ElementAtOrDefault(++i), out var port) && port is > 0 and <= 65535,
                "--name" => !string.IsNullOrWhiteSpace(args.ElementAtOrDefault(++i)),
                _ => false
            };
            if (isValid)
                continue;

            AnsiConsole.MarkupLine("[yellow]Usage: sif hub install|run [[--port <port>]] [[--name <name>]][/]");
            return false;
        }

        if (HubProgram.FindProblem() is not { } problem)
            return true;

        AnsiConsole.MarkupLine($"[red]{problem.EscapeMarkup()}[/]");
        return false;
    }

    /// <summary>Waits until the hub has written its admin file, which it does once it accepts connections.</summary>
    private static async Task<HubAdminInfo?> WaitForHubAsync(CancellationToken cancellationToken)
    {
        var started = TimeProvider.System.GetTimestamp();
        while (TimeProvider.System.GetElapsedTime(started) < StartTimeout && !cancellationToken.IsCancellationRequested)
        {
            if (HubFiles.TryReadJson<HubAdminInfo>(AdminPath) is { } admin)
                return admin;
            await Task.Delay(100, CancellationToken.None);
        }

        return null;
    }

    private static bool IsOwnHub(HubLinkInfo link) =>
        link.Urls.Count > 0 && Uri.TryCreate(link.Urls[0], UriKind.Absolute, out var url) && url.IsLoopback;

    /// <summary>Pairs this machine with the hub it runs, unless it reports to another one.</summary>
    private static async Task JoinOwnHubAsync(HubAdminInfo admin)
    {
        var url = HubClient.LocalUrl(admin.Port);
        var link = HubFiles.TryReadJson<HubLinkInfo>(HubFiles.DefaultLinkPath);
        if (link is not null && !IsOwnHub(link) && link.Fingerprint != admin.Fingerprint)
        {
            AnsiConsole.MarkupLine($"[yellow]Chats on this machine still report to the hub '{link.Name.EscapeMarkup()}'.[/] To change that, run `sif hub leave` and then this command again.");
            return;
        }

        if (link is not null && link.Urls.Contains(url) && link.Fingerprint == admin.Fingerprint &&
            await HubClient.CheckAsync(url, link) is { Known: true })
            return;

        try
        {
            var code = await HubClient.NewPairingCodeAsync(admin);
            HubFiles.WriteJson(HubFiles.DefaultLinkPath, await HubClient.JoinAsync(url, code.Code, Environment.MachineName, link));
            AnsiConsole.MarkupLine("New sif chats on this machine report to it.");
        }
        catch (Exception ex) when (IsConnectionError(ex) || ex is HubJoinException)
        {
            AnsiConsole.MarkupLine($"[yellow]Could not connect this machine's own chats:[/] {ex.Message.EscapeMarkup()}");
        }
    }

    private static async Task ShowAccessAsync(int port)
    {
        AnsiConsole.MarkupLine("\nOpen it in a browser:");
        foreach (var url in HubAddresses.Urls(port))
            AnsiConsole.MarkupLine($"  [bold]{url.EscapeMarkup()}[/]");
        AnsiConsole.MarkupLine("[dim]The browser warns once about the certificate, because the hub made it itself.[/]");

        if (IsOnPath("tailscale"))
        {
            AnsiConsole.MarkupLine("\nTo reach it from anywhere on your tailnet, without the warning:");
            AnsiConsole.MarkupLine($"  tailscale serve --bg https+insecure://localhost:{port}");
        }

        if (OperatingSystem.IsLinux() && await IsActiveAsync("ufw"))
        {
            AnsiConsole.MarkupLine("\nThe ufw firewall is on. Other devices can only connect after:");
            AnsiConsole.MarkupLine($"  sudo ufw allow {port}");
        }

        AnsiConsole.MarkupLine("\nTo add another machine, run [bold]sif hub pair[/] here.");
    }

    private static bool IsOnPath(string command) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(directory => File.Exists(Path.Combine(directory, command)));

    private static async Task<bool> IsActiveAsync(string service)
    {
        try
        {
            return (await AgentApp.RunProcessAsync("systemctl", ["is-active", "--quiet", service])).ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static bool EnsurePassword() => File.Exists(PasswordPath) || SetPassword();

    private static bool SetPassword()
    {
        string password;
        if (Console.IsInputRedirected)
        {
            password = Console.In.ReadLine() ?? "";
            if (password.Length < HubSecrets.MinPasswordLength)
            {
                AnsiConsole.MarkupLine($"[red]The password needs at least {HubSecrets.MinPasswordLength} characters.[/]");
                return false;
            }
        }
        else
        {
            AnsiConsole.MarkupLine("Anyone with this password can steer your chats, and through them run commands on your machines.");
            password = AnsiConsole.Prompt(new TextPrompt<string>("Password for the hub:").Secret()
                .Validate(value => value.Length >= HubSecrets.MinPasswordLength
                    ? ValidationResult.Success()
                    : ValidationResult.Error($"[red]Use at least {HubSecrets.MinPasswordLength} characters.[/]")));
            if (AnsiConsole.Prompt(new TextPrompt<string>("Repeat it:").Secret().AllowEmpty()) != password)
            {
                AnsiConsole.MarkupLine("[red]The passwords are not the same. Nothing was changed.[/]");
                return false;
            }
        }

        HubFiles.Write(PasswordPath, Encoding.UTF8.GetBytes(HubSecrets.HashPassword(password)));
        AnsiConsole.MarkupLine("[green]Password saved.[/]");
        return true;
    }

    private static async Task<int> PairAsync()
    {
        if (HubFiles.TryReadJson<HubAdminInfo>(AdminPath) is { } admin)
        {
            try
            {
                var code = await HubClient.NewPairingCodeAsync(admin);
                AnsiConsole.MarkupLine($"Run this on the other machine within {code.ExpiresInSeconds / 60} minutes. It works once:\n");
                AnsiConsole.MarkupLine($"  [bold]{code.Command.EscapeMarkup()}[/]\n");
                return 0;
            }
            catch (Exception ex) when (IsConnectionError(ex))
            {
            }
        }

        AnsiConsole.MarkupLine("[yellow]No hub is running on this machine.[/] Start one with `sif hub install`.");
        return 1;
    }

    private static async Task<int> JoinAsync(string[] args)
    {
        var url = args.Length > 0 ? HubClient.ParseAddress(args[0]) : await FindHubAsync();
        if (url is null)
        {
            if (args.Length > 0)
                AnsiConsole.MarkupLine($"[red]'{args[0].EscapeMarkup()}' is not an address.[/]");
            AnsiConsole.MarkupLine("Run `sif hub pair` on the hub's machine, or choose Add a machine on its page, and use the command it shows.");
            return 1;
        }

        var code = args.ElementAtOrDefault(1);
        if (code is null)
        {
            if (Console.IsInputRedirected)
            {
                AnsiConsole.MarkupLine("[yellow]Usage: sif hub join <address> <code>[/]");
                return 1;
            }

            code = AnsiConsole.Prompt(new TextPrompt<string>("Pairing code [dim](from `sif hub pair` on the hub's machine)[/]:"));
        }

        try
        {
            var previous = HubFiles.TryReadJson<HubLinkInfo>(HubFiles.DefaultLinkPath);
            var link = await HubClient.JoinAsync(url, code, Environment.MachineName, previous);
            HubFiles.WriteJson(HubFiles.DefaultLinkPath, link);
            AnsiConsole.MarkupLine($"[green]Joined the hub '{link.Name.EscapeMarkup()}'.[/] New sif chats on this machine report to it.");
            return 0;
        }
        catch (HubJoinException ex)
        {
            AnsiConsole.MarkupLine($"[red]{ex.Message.EscapeMarkup()}[/]");
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            AnsiConsole.MarkupLine($"[red]Could not reach a hub at {url.EscapeMarkup()}:[/] {ex.Message.EscapeMarkup()}");
            AnsiConsole.MarkupLine($"[dim]If the hub is running, a firewall on its machine may block port {new Uri(url).Port}.[/]");
        }

        return 1;
    }

    private static async Task<string?> FindHubAsync()
    {
        var hubs = await AnsiConsole.Status().StartAsync("Looking for a hub on this network...", _ => HubDiscovery.FindAsync(everyAddress: true));
        if (hubs.Count == 0)
        {
            AnsiConsole.MarkupLine("[yellow]No hub answered on this network.[/]");
            return null;
        }

        if (hubs.Count == 1 || Console.IsInputRedirected)
        {
            AnsiConsole.MarkupLine($"Found the hub '{hubs[0].Name.EscapeMarkup()}' at {hubs[0].Url.EscapeMarkup()}");
            return hubs[0].Url;
        }

        return AnsiConsole.Prompt(new SelectionPrompt<DiscoveredHub>()
            .Title("Which hub?")
            .UseConverter(hub => $"{hub.Name} ({hub.Url})".EscapeMarkup())
            .AddChoices(hubs)).Url;
    }

    private static int Leave()
    {
        if (HubFiles.TryReadJson<HubLinkInfo>(HubFiles.DefaultLinkPath) is not { } link)
        {
            AnsiConsole.MarkupLine("[yellow]This machine has not joined a hub.[/]");
            return 1;
        }

        File.Delete(HubFiles.DefaultLinkPath);
        AnsiConsole.MarkupLine($"[green]Left the hub '{link.Name.EscapeMarkup()}'.[/] Chats that are already open keep reporting until you close them.");
        AnsiConsole.MarkupLine("[dim]You can also remove this machine on the hub's Machines page, which disconnects them now.[/]");
        return 0;
    }

    private static async Task<int> ShowStatusAsync()
    {
        if (HubService.IsInstalled)
            AnsiConsole.MarkupLine($"The hub is installed as a service on this machine [dim](log: {HubService.LogCommand.EscapeMarkup()})[/].");

        if (HubFiles.TryReadJson<HubLinkInfo>(HubFiles.DefaultLinkPath) is not { } link)
        {
            AnsiConsole.MarkupLine("This machine has not joined a hub.");
            return 0;
        }

        AnsiConsole.MarkupLine($"Chats on this machine report to the hub '{link.Name.EscapeMarkup()}'.");
        foreach (var url in link.Urls)
        {
            var (reachable, known) = await HubClient.CheckAsync(url, link);
            AnsiConsole.MarkupLine($"  {url.EscapeMarkup()}  " + (known
                ? "[green]connected[/]"
                : reachable ? "[red]this machine was removed; join again[/]" : "[dim]no answer[/]"));
            if (known)
                return 0;
        }

        return 1;
    }

    private static bool IsConnectionError(Exception ex) =>
        ex is HttpRequestException or OperationCanceledException or JsonException or SocketException or IOException;
}
