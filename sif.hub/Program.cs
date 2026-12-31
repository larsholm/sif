using sif.hub;

var options = HubOptions.Parse(args);
if (options is null)
{
    Console.Error.WriteLine("Usage: sif-hub [--port <port>] [--name <name>] [--data <directory>] [--service] [--attached]");
    return 2;
}

if (!File.Exists(HubFiles.PasswordPath(options.DataDirectory)))
{
    Console.Error.WriteLine("The hub has no password yet. Run `sif hub password` first.");
    return 1;
}

HubServer server;
try
{
    server = await HubServer.StartAsync(options);
}
catch (IOException ex)
{
    Console.Error.WriteLine($"Could not start the hub on port {options.Port}: {ex.Message}");
    return 1;
}

await using (server)
{
    Console.WriteLine($"sif hub '{options.Name}' is running:");
    foreach (var url in HubAddresses.Urls(server.Port))
        Console.WriteLine($"  {url}");

    if (options.Attached)
    {
        _ = Task.Run(async () =>
        {
            while (await Console.In.ReadLineAsync() is not null)
            {
            }

            server.Stop();
        });
    }

    await server.WaitForShutdownAsync();
}

return 0;
