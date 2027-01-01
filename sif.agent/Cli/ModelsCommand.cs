using Spectre.Console;
using sif.agent.Services;

namespace sif.agent;

/// <summary>
/// The <c>sif models</c> command, and the profile and model prompts it shares with
/// <c>/model</c> in chat and with <c>sif setup</c>.
/// </summary>
internal static class ModelsCommand
{
    internal static async Task<string?> PromptForModelProfile(AgentConfig config)
    {
        if (Console.IsInputRedirected || Console.IsOutputRedirected)
        {
            ShowModelProfiles(config);
            return null;
        }

        var providers = ModelSelection.BuildProviderChoices(config);
        if (providers.Count == 0)
        {
            ShowModelProfiles(config);
            return null;
        }

        var cancelProvider = new ModelProviderSelection(null, "[dim]Cancel[/]");
        while (true)
        {
            var provider = providers.Count == 1 ? providers[0] : AnsiConsole.Prompt(
                new SelectionPrompt<ModelProviderSelection> { CancelResult = () => cancelProvider }
                    .Title("Model provider")
                    .PageSize(12)
                    .EnableSearch()
                    .SearchPlaceholderText("[grey]Type to search providers[/]")
                    .UseConverter(choice => choice.Label)
                    .AddChoices(providers.Append(cancelProvider)));
            if (provider == cancelProvider)
                return null;

            var catalogs = new Dictionary<string, IReadOnlyList<AvailableModel>>();
            if (provider.Name is not null && config.Providers.TryGetValue(provider.Name, out var settings))
            {
                catalogs[provider.Name] = await AnsiConsole.Status().StartAsync("Fetching provider models...",
                    _ => ModelCatalogService.FetchAsync(settings.BaseUrl, config.GetProviderApiKey(provider.Name)));
            }
            var choices = ModelSelection.BuildChoices(config, catalogs, provider.Name).ToList();
            if (choices.Count == 0)
                AnsiConsole.MarkupLine("[yellow]No models found for this provider. Use 'sif models add' to add one manually.[/]");

            var back = new ModelSelection(null, null, "", null);
            choices.Add(back);
            var selected = AnsiConsole.Prompt(
                new SelectionPrompt<ModelSelection> { CancelResult = () => back }
                    .Title($"Model — {provider.Label}")
                    .PageSize(12)
                    .EnableSearch()
                    .SearchPlaceholderText("[grey]Type to search models or profiles[/]")
                    .UseConverter(choice => choice == back
                        ? providers.Count > 1 ? "[dim]Back to providers[/]" : "[dim]Cancel[/]"
                        : choice.Label)
                    .MoreChoicesText("[grey](Move up and down to show more models)[/]")
                    .AddChoices(choices));
            if (selected != back)
                return selected.GetOrCreateProfile(config);
            if (providers.Count == 1)
                return null;
        }
    }

    /// <summary>
    /// Switch the active profile, persist the change, and print the standard
    /// "Switched to profile" confirmation. Returns false (without messaging) if
    /// the profile does not exist, leaving the not-found message to the caller.
    /// </summary>
    internal static bool TrySwitchProfile(AgentConfig config, string name)
    {
        if (!config.SwitchProfile(name))
            return false;

        config.Save();
        var profile = config.Profiles[name];
        string? providerUrl = null;
        if (!string.IsNullOrEmpty(profile.Provider) && config.Providers.TryGetValue(profile.Provider, out var prov))
            providerUrl = prov.BaseUrl;
        AnsiConsole.MarkupLine($"[green]Switched to profile '{name.EscapeMarkup()}': {profile.Model.EscapeMarkup()} @ {providerUrl?.EscapeMarkup() ?? "(none)"}[/]");
        return true;
    }

    internal static void ShowModelProfiles(AgentConfig config)
    {
        var profiles = config.Profiles;
        if (profiles.Count == 0)
        {
            AnsiConsole.MarkupLine("[dim]No profiles configured. Use 'sif models add' or 'sif setup'.[/]\n");
            return;
        }

        var current = config.CurrentProfile ?? "default";
        AnsiConsole.MarkupLine($"[bold]Model Profiles[/] [dim](current: {current.EscapeMarkup()})[/]");
        AnsiConsole.WriteLine();

        var table = new Table();
        table.AddColumn("Name");
        table.AddColumn("Model");
        table.AddColumn("Provider");
        table.AddColumn("Compact");
        table.AddColumn("Active");

        foreach (var (name, profile) in profiles.OrderBy(p => p.Key))
        {
            var isActive = name == current;
            var providerLabel = !string.IsNullOrEmpty(profile.Provider) && config.Providers.TryGetValue(profile.Provider, out var prov)
                ? prov.DisplayLabel.EscapeMarkup()
                : "[dim](none)[/]";
            var compactLabel = profile.CompactionThreshold.HasValue
                ? $"{profile.CompactionThreshold.Value / 1000:0.0}k"
                : "global";
            table.AddRow(
                isActive ? $"[bold]{name.EscapeMarkup()}[/]" : name.EscapeMarkup(),
                profile.Model.EscapeMarkup(),
                providerLabel,
                compactLabel.EscapeMarkup(),
                isActive ? "[green]✓[/]" : "");
        }

        AnsiConsole.Write(table);
        AnsiConsole.WriteLine();
        AnsiConsole.MarkupLine("[dim]/model to select a profile, /model list to show this table[/]\n");
    }

    internal static async Task<string> PromptForModelAsync(string baseUrl, string apiKey, string currentModel)
    {
        var models = await AnsiConsole.Status().StartAsync("Fetching provider models...",
            _ => ModelCatalogService.FetchAsync(baseUrl, apiKey));
        if (models.Count == 0)
        {
            AnsiConsole.MarkupLine("[yellow]Could not fetch models from the endpoint; enter the model name manually.[/]");
            return PromptForManualModel(currentModel);
        }

        var manualChoice = new AvailableModel("");
        var choices = models
            .OrderBy(model => string.Equals(model.Id, currentModel, StringComparison.Ordinal) ? 0 : 1)
            .ThenBy(model => model.IsLoaded == false ? 1 : 0)
            .ThenBy(model => model.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();
        choices.Add(manualChoice);

        var selected = AnsiConsole.Prompt(
            new SelectionPrompt<AvailableModel>()
                .Title("Model")
                .PageSize(12)
                .EnableSearch()
                .SearchPlaceholderText("[grey]Type to search models[/]")
                .UseConverter(model => model == manualChoice ? "Enter manually..." :
                    ModelSelection.FormatLabel(model.Id.EscapeMarkup(), model.IsLoaded))
                .AddChoices(choices));

        return selected == manualChoice
            ? PromptForManualModel(currentModel)
            : selected.Id;
    }

    private static string PromptForManualModel(string currentModel)
    {
        return AnsiConsole.Prompt(
            new TextPrompt<string>("Model name")
                .DefaultValue(currentModel)
                .Validate(value => string.IsNullOrWhiteSpace(value)
                    ? ValidationResult.Error("[red]Model name is required.[/]")
                    : ValidationResult.Success()));
    }

    internal static async Task<int> RunAsync(string[] args)
    {
        var config = AgentConfig.Load();

        if (args.Length == 0 || args[0] == "list")
        {
            ShowModelsList(config);
            return 0;
        }

        var subcommand = args[0];

        return subcommand switch
        {
            "add" => await AddProfile(config, args.Skip(1).ToArray()),
            "switch" => await SwitchProfile(config, args.Skip(1).ToArray()),
            "remove" => RemoveProfile(config, args.Skip(1).ToArray()),
            _ => Usage("Unknown subcommand. Use: add, switch, remove, list"),
        };
    }

    private static void ShowModelsList(AgentConfig config)
    {
        var profiles = config.Profiles;
        if (profiles.Count == 0)
        {
            AnsiConsole.MarkupLine("[dim]No profiles configured. Use 'sif models add <name> --url <url> --model <model>' to add one.[/]");
            AnsiConsole.MarkupLine("[dim]Or use 'sif setup' for interactive setup.[/]");
            return;
        }

        AnsiConsole.MarkupLine($"[bold]Model Profiles[/] [dim](current: {config.CurrentProfile ?? "default"})[/]");
        AnsiConsole.WriteLine();

        var table = new Table();
        table.AddColumn("Name");
        table.AddColumn("Model");
        table.AddColumn("Provider");
        table.AddColumn("Compact");
        table.AddColumn("Active");

        foreach (var (name, profile) in profiles.OrderBy(p => p.Key))
        {
            var isActive = (config.CurrentProfile ?? "default") == name;
            var compactLabel = profile.CompactionThreshold.HasValue
                ? $"{profile.CompactionThreshold.Value / 1000:0.0}k"
                : "[dim]global[/]";

            table.AddRow(
                isActive ? $"[bold]{name.EscapeMarkup()}[/]" : name.EscapeMarkup(),
                profile.Model.EscapeMarkup(),
                profile.Provider?.EscapeMarkup() ?? "[dim](none)[/]",
                compactLabel,
                isActive ? "[green]✓[/]" : "");
        }

        AnsiConsole.Write(table);
        AnsiConsole.WriteLine();
        AnsiConsole.MarkupLine("[dim]Use 'sif models switch' to browse models, or 'sif models switch <name>' to change profiles.[/]");
        AnsiConsole.MarkupLine("[dim]Use 'sif models add <name> --url <url> --model <model> [--compact <tokens>] [--timeout <seconds>]' to add a profile.[/]");
        AnsiConsole.MarkupLine("[dim]Use 'sif models remove <name>' to delete a profile.[/]");
    }

    private static async Task<int> AddProfile(AgentConfig config, string[] args)
    {
        if (args.Length == 0)
        {
            AnsiConsole.MarkupLine("[yellow]Usage: sif models add <name> --url <url> --model <model> [--key <key>] [--compact <threshold>] [--timeout <seconds>][/]");
            return 1;
        }

        var name = args[0];
        string? baseUrl = null, apiKey = null, model = null;
        int? compactThreshold = null;
        int? modelTimeoutSeconds = null;
        bool nextIsValue = false;
        string? pendingFlag = null;

        for (var i = 1; i < args.Length; i++)
        {
            if (nextIsValue)
            {
                nextIsValue = false;
                if (pendingFlag == "--url" || pendingFlag == "-u") baseUrl = args[i];
                else if (pendingFlag == "--key" || pendingFlag == "-k") apiKey = args[i];
                else if (pendingFlag == "--model" || pendingFlag == "-m") model = args[i];
                else if (pendingFlag == "--compact" || pendingFlag == "--compact-threshold")
                {
                    if (int.TryParse(args[i], out var compact)) compactThreshold = compact;
                }
                else if (pendingFlag == "--timeout" || pendingFlag == "--model-timeout")
                {
                    if (int.TryParse(args[i], out var timeout)) modelTimeoutSeconds = timeout;
                }
                pendingFlag = null;
                continue;
            }

            if (args[i] is "--url" or "-u" or "--key" or "-k" or "--model" or "-m" or "--compact" or "--compact-threshold" or "--timeout" or "--model-timeout")
            {
                nextIsValue = true;
                pendingFlag = args[i];
                continue;
            }

            if (args[i].StartsWith("--url=")) baseUrl = args[i]["--url=".Length..];
            else if (args[i].StartsWith("-u=")) baseUrl = args[i][3..];
            else if (args[i].StartsWith("--key=")) apiKey = args[i]["--key=".Length..];
            else if (args[i].StartsWith("-k=")) apiKey = args[i][3..];
            else if (args[i].StartsWith("--model=")) model = args[i]["--model=".Length..];
            else if (args[i].StartsWith("-m=")) model = args[i][3..];
            else if (args[i].StartsWith("--compact="))
            {
                var val = args[i]["--compact=".Length..];
                if (int.TryParse(val, out var compact)) compactThreshold = compact;
            }
            else if (args[i].StartsWith("--compact-threshold="))
            {
                var val = args[i]["--compact-threshold=".Length..];
                if (int.TryParse(val, out var compact)) compactThreshold = compact;
            }
            else if (args[i].StartsWith("--timeout="))
            {
                var val = args[i]["--timeout=".Length..];
                if (int.TryParse(val, out var timeout)) modelTimeoutSeconds = timeout;
            }
            else if (args[i].StartsWith("--model-timeout="))
            {
                var val = args[i]["--model-timeout=".Length..];
                if (int.TryParse(val, out var timeout)) modelTimeoutSeconds = timeout;
            }
        }

        if (string.IsNullOrEmpty(baseUrl))
        {
            AnsiConsole.MarkupLine("[yellow]--url is required.[/]");
            return 1;
        }
        if (string.IsNullOrEmpty(model))
        {
            if (Console.IsInputRedirected || Console.IsOutputRedirected)
            {
                AnsiConsole.MarkupLine("[yellow]--model is required in a non-interactive terminal.[/]");
                return 1;
            }
            model = await PromptForModelAsync(baseUrl, apiKey ?? "", config.Model);
        }

        if (config.Profiles.ContainsKey(name))
        {
            if (!AnsiConsole.Confirm($"Profile '{name.EscapeMarkup()}' already exists. Overwrite?", false))
                return 1;
        }

        // Create or update the provider
        var providerName = name;
        config.Providers[providerName] = new ProviderConfig
        {
            Name = providerName,
            BaseUrl = baseUrl.TrimEnd('/'),
            ApiKey = string.IsNullOrEmpty(apiKey) ? null : apiKey,
            TimeoutSeconds = modelTimeoutSeconds
        };

        config.Profiles[name] = new ModelProfile
        {
            Name = name,
            Provider = providerName,
            Model = model,
            Temperature = null,
            MaxTokens = null,
            ThinkingEnabled = true,
            CompactionThreshold = compactThreshold
        };

        // If this is the first profile or user wants to switch to it, make it active
        if (config.CurrentProfile == null || config.Profiles.Count == 1)
            config.CurrentProfile = name;

        config.Save();
        AnsiConsole.MarkupLine($"[green]Profile '{name.EscapeMarkup()}' saved.[/]");
        return 0;
    }

    private static async Task<int> SwitchProfile(AgentConfig config, string[] args)
    {
        var name = args.Length == 0 ? await PromptForModelProfile(config) : args[0];
        if (name is null)
            return 0;
        if (TrySwitchProfile(config, name))
            return 0;

        AnsiConsole.MarkupLine($"[red]Profile '{name.EscapeMarkup()}' not found. Use 'sif models list' to see available profiles.[/]");
        return 1;
    }

    private static int RemoveProfile(AgentConfig config, string[] args)
    {
        if (args.Length == 0)
        {
            AnsiConsole.MarkupLine("[yellow]Usage: sif models remove <name>[/]");
            return 1;
        }

        var name = args[0];
        if (!config.Profiles.ContainsKey(name))
        {
            AnsiConsole.MarkupLine($"[red]Profile '{name.EscapeMarkup()}' not found.[/]");
            return 1;
        }

        var force = args.Length > 1 && (args[1] is "-y" or "--yes" or "--force");

        if (config.Profiles.Count == 1)
        {
            AnsiConsole.MarkupLine("[yellow]Cannot remove the last profile. Use 'sif config --set' to change settings instead.[/]");
            return 1;
        }

        if (!force && !AnsiConsole.Confirm($"Remove profile '{name.EscapeMarkup()}'?", false))
            return 1;

        config.Profiles.Remove(name);

        if (config.CurrentProfile == name)
        {
            config.CurrentProfile = config.Profiles.Keys.First();
            AnsiConsole.MarkupLine($"[dim]Switched to profile '{config.CurrentProfile.EscapeMarkup()}' (was active).[/]");
        }

        config.Save();
        AnsiConsole.MarkupLine($"[green]Profile '{name.EscapeMarkup()}' removed.[/]");
        return 0;
    }

    private static int Usage(string message)
    {
        AnsiConsole.MarkupLine($"[yellow]{message.EscapeMarkup()}[/]");
        return 1;
    }
}
