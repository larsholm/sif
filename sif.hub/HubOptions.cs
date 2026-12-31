namespace sif.hub;

/// <param name="ExitWhenUpdated">Stop once sif is updated, for a service manager to start the new version.</param>
/// <param name="Attached">Stop when standard input closes, which happens when the sif process that started the hub ends.</param>
/// <param name="LocalOnly">Accept connections from this machine only. Tests use it, because listening on the network makes Windows ask about the firewall.</param>
internal sealed record HubOptions(
    string DataDirectory,
    string Name,
    int Port = HubProtocol.DefaultPort,
    bool ExitWhenUpdated = false,
    bool Attached = false,
    bool LocalOnly = false)
{
    public static HubOptions? Parse(string[] args)
    {
        var options = new HubOptions(HubFiles.DefaultDataDirectory, Environment.MachineName);
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--service")
            {
                options = options with { ExitWhenUpdated = true };
                continue;
            }

            if (args[i] == "--attached")
            {
                options = options with { Attached = true };
                continue;
            }

            if (i + 1 >= args.Length)
                return null;

            var value = args[++i];
            switch (args[i - 1])
            {
                case "--port" when int.TryParse(value, out var port) && port is > 0 and <= 65535:
                    options = options with { Port = port };
                    break;
                case "--name" when !string.IsNullOrWhiteSpace(value):
                    options = options with { Name = value.Trim() };
                    break;
                case "--data":
                    options = options with { DataDirectory = Path.GetFullPath(value) };
                    break;
                default:
                    return null;
            }
        }

        return options;
    }
}
