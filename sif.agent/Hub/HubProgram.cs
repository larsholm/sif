using System.Diagnostics;

namespace sif.agent;

/// <summary>Starts the hub, which is a program of its own in the hub folder next to sif.</summary>
internal static class HubProgram
{
    /// <summary>The .NET installation that runs sif.</summary>
    public static string DotnetRoot { get; } = Path.GetFullPath(
        Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "..", "..", ".."));

    private static string ProgramPath => Path.Combine(AppContext.BaseDirectory, "hub", "sif-hub.dll");

    /// <summary>Says what is missing to run the hub, or null.</summary>
    public static string? FindProblem()
    {
        if (!File.Exists(ProgramPath))
            return $"This installation of sif has no hub ({ProgramPath} is missing).";

        return Directory.Exists(Path.Combine(DotnetRoot, "shared", "Microsoft.AspNetCore.App"))
            ? null
            : $"The hub needs the ASP.NET Core runtime, which is not installed in {DotnetRoot}. " +
              "Install the package your system calls aspnet-runtime or aspnetcore-runtime, or get it from https://dotnet.microsoft.com/download.";
    }

    public static Process Start(IEnumerable<string> arguments)
    {
        var start = new ProcessStartInfo(Path.Combine(DotnetRoot, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"))
        {
            UseShellExecute = false,
            // The hub stops when this end closes, so it never outlives sif.
            RedirectStandardInput = true
        };
        start.ArgumentList.Add(ProgramPath);
        start.ArgumentList.Add("--attached");
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        return Process.Start(start)!;
    }
}
