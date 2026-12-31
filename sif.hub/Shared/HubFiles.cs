using System.Text.Json;

namespace sif.hub;

/// <summary>Where the hub and its paired sessions keep their files, readable only by the user.</summary>
internal static class HubFiles
{
    private static string SifRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".sif");

    public static string DefaultDataDirectory => Path.Combine(SifRoot, "hub");
    public static string DefaultLinkPath => Path.Combine(SifRoot, "hub-link.json");

    public static string PasswordPath(string dataDirectory) => Path.Combine(dataDirectory, "password");
    public static string AdminPath(string dataDirectory) => Path.Combine(dataDirectory, "admin.json");

    public static T? TryReadJson<T>(string path) where T : class
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), HubProtocol.Json) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public static void WriteJson<T>(string path, T value) => Write(path, JsonSerializer.SerializeToUtf8Bytes(value, HubProtocol.Json));

    public static void Write(string path, byte[] content)
    {
        CreatePrivateDirectory(Path.GetDirectoryName(path)!);

        // The name is unique because several sif processes can write the same file.
        var temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        using (var stream = new FileStream(temporaryPath, options))
            stream.Write(content);

        File.Move(temporaryPath, path, overwrite: true);
    }

    private static void CreatePrivateDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(path);
        else
            Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }
}
