using System.Diagnostics;
using sif.agent.Services;

namespace sif.agent;

/// <summary>
/// Loads images the user attaches with /image: from a file path, or from the
/// clipboard when no path is given.
/// </summary>
internal static class ImageAttachments
{
    private static readonly TimeSpan ClipboardTimeout = TimeSpan.FromSeconds(5);

    public static async Task<(ChatImage? Image, string? Error)> LoadAsync(string argument)
    {
        if (string.IsNullOrWhiteSpace(argument))
            return await ReadClipboardAsync();

        var path = NormalizePath(argument);
        if (Directory.Exists(path))
            return (null, $"{path} is a directory, not an image file.");
        if (!File.Exists(path))
            return (null, $"File not found: {path}");

        var image = ImageFiles.TryLoad(path, out var error);
        return (image, image is null ? $"{path}: {error}" : null);
    }

    /// <summary>
    /// Accepts the forms a path takes when typed, pasted or dropped on a
    /// terminal: quoted, as a file:// URI, or starting with ~.
    /// </summary>
    internal static string NormalizePath(string argument)
    {
        var path = argument.Trim();
        if (path.Length >= 2 && (path[0] == '\'' || path[0] == '"') && path[^1] == path[0])
            path = path[1..^1];

        if (path.StartsWith("file://", StringComparison.OrdinalIgnoreCase) &&
            Uri.TryCreate(path, UriKind.Absolute, out var uri))
        {
            path = uri.LocalPath;
        }

        if (path == "~" || path.StartsWith("~/", StringComparison.Ordinal))
            path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path.TrimStart('~').TrimStart('/'));

        return Path.GetFullPath(path);
    }

    private static async Task<(ChatImage? Image, string? Error)> ReadClipboardAsync()
    {
        byte[]? data;
        if (ExecutableLocator.Find(["wl-paste"]) is { } wlPaste)
        {
            var types = await RunAsync(wlPaste, ["--list-types"]);
            var type = PickImageType(types is null ? "" : System.Text.Encoding.UTF8.GetString(types));
            if (type is null)
                return (null, "The clipboard holds no image. Give a file path: /image <path>");
            data = await RunAsync(wlPaste, ["--no-newline", "--type", type]);
        }
        else if (ExecutableLocator.Find(["xclip"]) is { } xclip)
        {
            var types = await RunAsync(xclip, ["-selection", "clipboard", "-t", "TARGETS", "-o"]);
            var type = PickImageType(types is null ? "" : System.Text.Encoding.UTF8.GetString(types));
            if (type is null)
                return (null, "The clipboard holds no image. Give a file path: /image <path>");
            data = await RunAsync(xclip, ["-selection", "clipboard", "-t", type, "-o"]);
        }
        else
        {
            return (null, "Reading an image from the clipboard needs wl-paste or xclip. Give a file path: /image <path>");
        }

        if (data is not { Length: > 0 })
            return (null, "Could not read the image from the clipboard.");

        var image = ImageFiles.FromBytes(data, "clipboard", out var error);
        return (image, image is null ? $"Clipboard: {error}" : null);
    }

    /// <summary>Picks a clipboard type the model accepts, preferring PNG.</summary>
    internal static string? PickImageType(string typeList)
    {
        var types = typeList.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string[] preferred = ["image/png", "image/jpeg", "image/webp", "image/gif"];
        return preferred.FirstOrDefault(type => types.Contains(type, StringComparer.OrdinalIgnoreCase));
    }

    private static async Task<byte[]?> RunAsync(string fileName, IEnumerable<string> arguments)
    {
        var psi = new ProcessStartInfo(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments)
            psi.ArgumentList.Add(argument);

        Process? process = null;
        try
        {
            process = Process.Start(psi);
            if (process is null)
                return null;

            using var timeout = new CancellationTokenSource(ClipboardTimeout);
            using var output = new MemoryStream();
            var copy = process.StandardOutput.BaseStream.CopyToAsync(output, timeout.Token);
            var drainErrors = process.StandardError.ReadToEndAsync(timeout.Token);
            await Task.WhenAll(copy, drainErrors, process.WaitForExitAsync(timeout.Token));
            return process.ExitCode == 0 ? output.ToArray() : null;
        }
        catch (Exception ex) when (ex is OperationCanceledException or System.ComponentModel.Win32Exception or IOException)
        {
            try { process?.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            return null;
        }
        finally
        {
            process?.Dispose();
        }
    }
}
