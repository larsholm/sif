using Spectre.Console;
using sif.agent.Services;

namespace sif.agent;

/// <summary>The <c>sif secure</c> command: moves API keys into the platform credential store.</summary>
internal static class SecureCommand
{
    internal static async Task<int> RunAsync(string[] args)
    {
        var credentialStore = SecureCredentialStoreFactory.Create();
        var config = AgentConfig.Load();

        if (args.Length == 0 || args[0] == "help")
        {
            AnsiConsole.MarkupLine("[bold]sif secure[/] - Manage secure API key storage");
            AnsiConsole.WriteLine();
            AnsiConsole.MarkupLine("  [bold]migrate[/]  Move all API keys (global and profiles) to secure storage");
            AnsiConsole.MarkupLine("  [bold]status[/]   Show status of secure API key storage");
            AnsiConsole.MarkupLine("  [bold]clear[/]    Clear secure storage");
            AnsiConsole.MarkupLine("  [bold]restore[/]  Restore API keys from secure storage (not recommended)");
            return 0;
        }

        var subcommand = args[0].ToLowerInvariant();

        switch (subcommand)
        {
            case "migrate":
                bool migrationsPerformed = false;

                // Migrate providers (API keys are now stored on providers, not profiles)
                foreach (var provider in config.Providers.Values)
                {
                    if (!string.IsNullOrEmpty(provider.ApiKey))
                    {
                        var credentialName = $"api-key-{provider.Name}";
                        // Only drop the plain-text key once it can be read back unchanged.
                        var success = await credentialStore.StoreAsync(credentialName, provider.ApiKey)
                            && await credentialStore.RetrieveAsync(credentialName) == provider.ApiKey;
                        if (success)
                        {
                            provider.ApiKey = null;
                            provider.UseSecureApiKeyStorage = true;
                            migrationsPerformed = true;
                        }
                        else
                        {
                            AnsiConsole.MarkupLine($"[red]✗ Failed to migrate API key for provider '{provider.Name}'[/]");
                        }
                    }
                }

                if (migrationsPerformed)
                {
                    config.Save();
                    AnsiConsole.MarkupLine("[green]✓ All API keys migrated to secure storage.[/]");
                }
                else
                {
                    AnsiConsole.MarkupLine("[yellow]No plain-text API keys found to migrate.[/]");
                }
                return 0;

            case "status":
                AnsiConsole.MarkupLine($"[bold]Secure Credential Storage Status[/] [dim]({credentialStore.StorageType})[/]");
                var table = new Table();
                table.AddColumn("Type");
                table.AddColumn("Name");
                table.AddColumn("Secure");
                
                foreach(var p in config.Providers.Values)
                {
                    table.AddRow("Provider", p.Name, p.UseSecureApiKeyStorage ? "[green]Yes[/]" : "[red]No[/]");
                }
                AnsiConsole.Write(table);
                return 0;

            case "clear":
                // ... (implementation for clearing all keys)
                AnsiConsole.MarkupLine("[yellow]Clear command not yet fully implemented for all keys.[/]");
                return 1;

            case "restore":
                // ... (implementation for restoring keys)
                AnsiConsole.MarkupLine("[yellow]Restore command not yet fully implemented for all keys.[/]");
                return 1;

            default:
                AnsiConsole.MarkupLine($"[red]Unknown secure command: {subcommand}[/]");
                return 1;
        }
    }
}
