using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Spectre.Console;
using sif.agent.Services;
using sif.agent.Services.Tools;

namespace sif.agent;

/// <summary>
/// Defines and executes tools available to the agent.
/// </summary>
internal static class ToolRegistry
{
    private const int BinarySniffBytes = 8192;

    public static List<OpenAI.Chat.ChatTool> GetTools(string[] enabled) => ToolSchemas.GetTools(enabled);

    public static async Task<string> ExecuteAsync(string toolName, string argumentsJson, CancellationToken cancellationToken = default) =>
        (await ExecuteWithImagesAsync(toolName, argumentsJson, cancellationToken)).Text;

    /// <summary>
    /// Runs a tool and returns its text together with any images it produced,
    /// such as an image file returned by read.
    /// </summary>
    public static async Task<ToolOutput> ExecuteWithImagesAsync(string toolName, string argumentsJson, CancellationToken cancellationToken = default)
    {
        if (!JsonArgs.TryParseObject(argumentsJson, out var argsDoc, out var argsError))
            return $"Error: Tool '{toolName}' expected JSON object arguments. {argsError}";

        using (argsDoc)
        {
            var root = argsDoc.RootElement;

            return toolName switch
            {
                "read" => RunRead(root),
                "bash" => await RunBashAsync(root, cancellationToken),
                "edit" => RunEdit(root),
                "write" => RunWrite(root),
                "sleep" => await RunSleepAsync(root, cancellationToken),
                "serve" => RunServe(root),
                "ctx_index" => RunContextIndex(root),
                "ctx_search" => RunContextSearch(root),
                "ctx_read" => RunContextRead(root),
                "ctx_stats" => ContextStore.Stats(),
                "roslyn_find_symbols" => await RunRoslynFindSymbols(root),
                "roslyn_get_diagnostics" => await RunRoslynGetDiagnostics(root),
                _ => $"Error: Unknown tool '{toolName}'"
            };
        }
    }

    private static string RunContextIndex(JsonElement root)
    {
        var source = JsonArgs.String(root, "manual", "source", "name", "title", "label");
        var content = JsonArgs.String(root, "", "content", "text", "data", "value", "blob");
        if (string.IsNullOrEmpty(content))
            return "Error: content is required.";
        return ContextStore.StoreAndDescribe(source, content);
    }

    private static string RunContextSearch(JsonElement root)
    {
        var query = JsonArgs.String(root, "", "query", "q", "search", "term", "text");
        var limit = JsonArgs.Int(root, 8, "limit", "max", "maxResults", "max_results");
        if (string.IsNullOrEmpty(query))
            return "Error: query is required.";
        return ContextStore.Search(query, limit);
    }

    private static string RunContextRead(JsonElement root)
    {
        var id = JsonArgs.String(root, "", "id", "contextId", "context_id", "key", "handle");
        var query = JsonArgs.String(root, "", "query", "q", "search", "focus");
        var maxChars = JsonArgs.Int(root, 32000, "maxChars", "max_chars", "limit", "max", "chars");
        if (string.IsNullOrEmpty(id))
            return "Error: id is required.";
        return ContextStore.Read(id, query, maxChars);
    }

    private static async Task<string> RunRoslynFindSymbols(JsonElement root)
    {
        // Accept solutionPath, projectPath, or path (camelCase or snake_case)
        var path = JsonArgs.String(root, "", "solutionPath", "solution_path", "projectPath", "project_path", "project", "path", "file");
            
        var name = JsonArgs.String(root, "", "name", "query", "q", "symbol");
        if (string.IsNullOrEmpty(name))
            return "Error: name is required.";
        if (!string.IsNullOrWhiteSpace(path) &&
            FileAccessPolicy.Authorize(ResolvePath(path), FileAccessKind.Read, "roslyn_find_symbols") is { } denied)
            return denied;

        return await RoslynTools.FindSymbolsAsync(path, name);
    }

    private static async Task<string> RunRoslynGetDiagnostics(JsonElement root)
    {
        // Accept multiple parameter name formats: camelCase, snake_case, or projectFilePath
        var projectPath = JsonArgs.String(root, "", "path", "file", "project", "projectPath", "project_path", "projectFilePath", "solutionPath", "solution_path");
        if (!string.IsNullOrWhiteSpace(projectPath) &&
            FileAccessPolicy.Authorize(ResolvePath(projectPath), FileAccessKind.Read, "roslyn_get_diagnostics") is { } denied)
            return denied;

        return await RoslynTools.GetDiagnosticsAsync(projectPath);
    }

    private static async Task<string> RunSleepAsync(JsonElement root, CancellationToken cancellationToken)
    {
        var seconds = JsonArgs.Double(root, 0, "seconds", "second", "duration", "delay", "time");
        if (seconds == 0 && JsonArgs.Double(root, 0, "ms", "milliseconds") is var milliseconds && milliseconds > 0)
            seconds = milliseconds / 1000;

        if (double.IsNaN(seconds) || double.IsInfinity(seconds))
            return "Error: seconds must be a finite number.";
        if (seconds < 0)
            return "Error: seconds must be greater than or equal to 0.";
        if (seconds > 60)
            return "Error: seconds must be less than or equal to 60.";

        await Task.Delay(TimeSpan.FromSeconds(seconds), cancellationToken);
        return $"Slept for {seconds:0.###} seconds.";
    }

    private static string RunServe(JsonElement root)
    {
        try
        {
            var pathArg = JsonArgs.String(root, "", "path", "dir", "directory", "root", "folder");
            var path = ResolvePath(pathArg ?? "");
            var bind = JsonArgs.String(root, "127.0.0.1", "bind", "host", "address");

            var port = JsonArgs.Int(root, 0, "port");

            if (FileAccessPolicy.Authorize(path, FileAccessKind.Read, "serve") is { } denied)
                return denied;
            if (!Directory.Exists(path))
                return $"Error: Directory not found: {path}";
            if (port < 0 || port > 65535)
                return "Error: port must be between 0 and 65535.";
            if (bind is not "127.0.0.1" and not "localhost" and not "0.0.0.0")
                return "Error: bind must be 127.0.0.1, localhost, or 0.0.0.0.";

            if (port == 0)
                port = GetFreeTcpPort(IPAddress.Loopback);

            var logPath = Path.Combine(Path.GetTempPath(), $"sif_http_{port}_{Guid.NewGuid():N}.log");

            var python = ExecutableLocator.Find(RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                ? ["python", "py"]
                : ["python3", "python"]);
            if (python == null)
                return "Error: Python was not found. Install Python or add it to PATH to use the serve tool.";

            File.WriteAllText(logPath, "");
            var psi = new ProcessStartInfo
            {
                FileName = python,
                WorkingDirectory = path,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            if (Path.GetFileNameWithoutExtension(python).Equals("py", StringComparison.OrdinalIgnoreCase))
                psi.ArgumentList.Add("-3");
            psi.ArgumentList.Add("-m");
            psi.ArgumentList.Add("http.server");
            psi.ArgumentList.Add(port.ToString());
            psi.ArgumentList.Add("--bind");
            psi.ArgumentList.Add(bind);

            var process = Process.Start(psi);
            if (process is null)
                return "Error: Failed to start HTTP server.";

            _ = PipeToLogAsync(process.StandardOutput, logPath);
            _ = PipeToLogAsync(process.StandardError, logPath);

            Thread.Sleep(300);
            if (process.HasExited)
            {
                var logText = File.Exists(logPath) ? File.ReadAllText(logPath).Trim() : "";
                return string.IsNullOrWhiteSpace(logText)
                    ? $"Error: HTTP server exited immediately with code {process.ExitCode}."
                    : $"Error: HTTP server exited immediately with code {process.ExitCode}.\n{logText}";
            }

            return $"Serving {path} at http://{bind}:{port}/\nPID: {process.Id}\nLog: {logPath}";
        }
        catch (JsonException ex)
        {
            return $"Error: Invalid JSON arguments: {ex.Message}";
        }
        catch (Exception ex)
        {
            return $"Error starting HTTP server: {ex.Message}";
        }
    }

    private static int GetFreeTcpPort(IPAddress address)
    {
        using var listener = new TcpListener(address, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static async Task PipeToLogAsync(StreamReader reader, string logPath)
    {
        try
        {
            while (await reader.ReadLineAsync() is { } line)
                await File.AppendAllTextAsync(logPath, line + Environment.NewLine);
        }
        catch
        {
            // Best-effort logging for background server processes.
        }
    }

    private static async Task<string> RunBashAsync(JsonElement root, CancellationToken cancellationToken)
    {
        var command = JsonArgs.String(root, "", "command", "cmd", "script", "shell", "input");
        if (string.IsNullOrWhiteSpace(command))
            return "Error: command is required.";

        var limit = JsonArgs.Int(root, 24000, "limit", "maxChars", "max_chars", "maxOutput", "max_output");
        limit = Math.Clamp(limit, 1000, 120000);

        // Parse timeout parameter (default 30s, max 600s, min 1s)
        var timeoutSeconds = JsonArgs.Double(root, 30, "timeout", "timeoutSeconds", "timeout_seconds", "seconds");
        if (double.IsNaN(timeoutSeconds) || double.IsInfinity(timeoutSeconds))
            return "Error: timeout must be a finite number.";
        if (timeoutSeconds < 1)
            return "Error: timeout must be at least 1 second.";
        if (timeoutSeconds > 600)
            return "Error: timeout must be at most 600 seconds (10 minutes).";
        var timeout = TimeSpan.FromSeconds(timeoutSeconds);

        var assessment = ShellCommandPolicy.Assess(command);
        if (assessment.RequiresApproval && !ShellCommandPolicy.PromptForApproval(assessment, command))
            return $"Error: Command not allowed. {assessment.Describe()}";

        try
        {
            var scriptPath = CreateShellScript(command, out var psi);

            try
            {
                using var process = Process.Start(psi);
                if (process is null) return "Error: Failed to start command.";

                var outputTask = process.StandardOutput.ReadToEndAsync();
                var errorTask = process.StandardError.ReadToEndAsync();
                var waitTask = process.WaitForExitAsync(cancellationToken);

                try
                {
                    if (await Task.WhenAny(waitTask, Task.Delay(timeout, cancellationToken)) != waitTask)
                    {
                        await TerminateProcessTreeAsync(process);
                        await Task.WhenAny(Task.WhenAll(outputTask, errorTask), Task.Delay(TimeSpan.FromSeconds(1)));
                        var output = ReadCompletedOrEmpty(outputTask);
                        var errors = ReadCompletedOrEmpty(errorTask);
                        var partial = FormatCommandResult(output, errors, limit);
                        return string.IsNullOrEmpty(partial)
                            ? $"Error: Command timed out after {timeoutSeconds:0.##}s."
                            : $"Error: Command timed out after {timeoutSeconds:0.##}s. Partial output:\n{partial}";
                    }

                    await waitTask;
                    var streamsTask = Task.WhenAll(outputTask, errorTask);
                    if (await Task.WhenAny(streamsTask, Task.Delay(TimeSpan.FromSeconds(1))) != streamsTask)
                    {
                        var output = ReadCompletedOrEmpty(outputTask);
                        var errors = ReadCompletedOrEmpty(errorTask);
                        var partial = FormatCommandResult(output, errors, limit);
                        return string.IsNullOrEmpty(partial)
                            ? "Command exited, but output streams stayed open. A background process may still be running."
                            : partial + "\n... (command exited, but output streams stayed open; a background process may still be running)";
                    }
                }
                catch (OperationCanceledException)
                {
                    await TerminateProcessTreeAsync(process);
                    throw;
                }

                cancellationToken.ThrowIfCancellationRequested();
                var result = FormatCommandResult(outputTask.Result, errorTask.Result, limit);
                var exitCode = process.ExitCode;
                if (exitCode != 0)
                    return string.IsNullOrEmpty(result)
                        ? $"(exit code {exitCode}, no output)"
                        : $"{result}\n(exit code {exitCode})";
                return string.IsNullOrEmpty(result) ? "(no output)" : result;
            }
            finally
            {
                try { File.Delete(scriptPath); } catch { }
            }
        }
        catch (Exception ex)
        {
            return $"Error executing command: {ex.Message}";
        }
    }

    private static async Task TerminateProcessTreeAsync(Process process)
    {
        try
        {
            if (process.HasExited)
                return;
        }
        catch
        {
            return;
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            try { process.Kill(true); } catch { }
            return;
        }

        var pids = GetUnixDescendantPids(process.Id)
            .Append(process.Id)
            .Distinct()
            .Reverse()
            .ToList();

        SignalUnixProcesses(pids, "TERM");
        await Task.Delay(750);

        try
        {
            if (process.HasExited)
                return;
        }
        catch
        {
            return;
        }

        SignalUnixProcesses(pids, "KILL");

        try
        {
            if (!process.HasExited)
                process.Kill();
        }
        catch
        {
            // Best-effort cleanup; callers still return timeout/cancel promptly.
        }
    }

    private static List<int> GetUnixDescendantPids(int rootPid)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "ps",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("-axo");
            psi.ArgumentList.Add("pid=,ppid=");
            using var ps = Process.Start(psi);

            if (ps == null)
                return [];

            var output = ps.StandardOutput.ReadToEnd();
            ps.WaitForExit(1000);

            var childrenByParent = new Dictionary<int, List<int>>();
            foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (parts.Length < 2 || !int.TryParse(parts[0], out var pid) || !int.TryParse(parts[1], out var parentPid))
                    continue;

                if (!childrenByParent.TryGetValue(parentPid, out var children))
                {
                    children = [];
                    childrenByParent[parentPid] = children;
                }
                children.Add(pid);
            }

            var descendants = new List<int>();
            var stack = new Stack<int>();
            stack.Push(rootPid);
            while (stack.Count > 0)
            {
                var parent = stack.Pop();
                if (!childrenByParent.TryGetValue(parent, out var children))
                    continue;

                foreach (var child in children)
                {
                    descendants.Add(child);
                    stack.Push(child);
                }
            }

            return descendants;
        }
        catch
        {
            return [];
        }
    }

    private static void SignalUnixProcesses(IEnumerable<int> pids, string signal)
    {
        foreach (var pid in pids)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "kill",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                psi.ArgumentList.Add($"-{signal}");
                psi.ArgumentList.Add(pid.ToString());
                using var kill = Process.Start(psi);
                kill?.WaitForExit(1000);
            }
            catch
            {
                // Best-effort process cleanup.
            }
        }
    }

    private static string ReadCompletedOrEmpty(Task<string> task)
    {
        if (!task.IsCompleted)
            return "";

        try
        {
            return task.Result;
        }
        catch
        {
            return "";
        }
    }

    private static string FormatCommandResult(string output, string errors, int limit)
    {
        var result = output.Trim();
        if (!string.IsNullOrEmpty(errors))
            result += (result.Length > 0 ? "\n" : "") + errors.Trim();

        if (result.Length > limit)
            result = result.Substring(0, limit) + $"\n... (truncated, {result.Length - limit} more chars; raise 'limit' or narrow the command)";

        return result;
    }

    private static string CreateShellScript(string command, out ProcessStartInfo psi)
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            var scriptPath = Path.Combine(Path.GetTempPath(), $"sif_shell_{Guid.NewGuid():N}.ps1");
            File.WriteAllText(scriptPath, command);
            var shell = ExecutableLocator.Find(["pwsh", "powershell"]) ?? "powershell.exe";
            psi = new ProcessStartInfo
            {
                FileName = shell,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                WorkingDirectory = Environment.CurrentDirectory,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-NoProfile");
            if (Path.GetFileNameWithoutExtension(shell).Equals("powershell", StringComparison.OrdinalIgnoreCase))
            {
                psi.ArgumentList.Add("-ExecutionPolicy");
                psi.ArgumentList.Add("Bypass");
            }
            psi.ArgumentList.Add("-File");
            psi.ArgumentList.Add(scriptPath);
            return scriptPath;
        }

        var bashScriptPath = Path.Combine(Path.GetTempPath(), $"sif_bash_{Guid.NewGuid():N}.sh");
        File.WriteAllText(bashScriptPath, "#!/bin/bash\n" + command);
        var chmod = Process.Start(new ProcessStartInfo("chmod", $"+x \"{bashScriptPath}\"") { UseShellExecute = false });
        if (chmod != null) chmod.WaitForExit();

        psi = new ProcessStartInfo
        {
            FileName = bashScriptPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = Environment.CurrentDirectory
        };
        return bashScriptPath;
    }

    private static ToolOutput RunRead(JsonElement root)
    {
        var path = ResolvePath(JsonArgs.String(root, "", "path", "file", "filePath", "file_path", "filename"));
        var skiplines = Math.Max(0, JsonArgs.Int(root, 0, "skiplines", "skipLines", "skip_lines", "skip", "offset"));
        var limit = JsonArgs.Int(root, 1000, "limit", "lines", "maxLines", "max_lines", "max");
        limit = Math.Clamp(limit, 1, 5000);

        if (string.IsNullOrWhiteSpace(path) || path == Environment.CurrentDirectory)
            return "Error: path is required.";

        if (FileAccessPolicy.Authorize(path, FileAccessKind.Read, "read") is { } denied)
            return denied;

        if (Directory.Exists(path))
            return $"Error: {path} is a directory, not a file. Use bash to list it.";

        if (!File.Exists(path))
            return $"Error: File not found: {path}";

        if (ImageFiles.HasImageSignature(path) && ReadImage(path) is { } image)
            return image;

        if (LooksBinary(path))
        {
            var ext = Path.GetExtension(path);
            var size = new FileInfo(path).Length;
            return $"Binary file ({(ext.Length > 0 ? ext.ToLowerInvariant() : "no extension")}, {size:N0} bytes)";
        }

        // Stream the file: only the requested lines are kept, but every line is
        // counted so the model learns how much is left.
        var taken = new List<string>(Math.Min(limit, 1024));
        var total = 0;
        foreach (var line in File.ReadLines(path))
        {
            if (total >= skiplines && taken.Count < limit)
                taken.Add(line);
            total++;
        }

        if (total == 0)
            return "(empty file)";
        if (skiplines >= total)
            return $"(the file has {total:N0} lines; skiplines={skiplines} is past the end)";

        var remaining = total - skiplines - taken.Count;
        var text = string.Join('\n', taken);
        return remaining > 0
            ? text + $"\n... ({remaining} more lines; pass skiplines={skiplines + taken.Count} to continue)"
            : text;
    }

    /// <summary>
    /// Returns an image file as an image for the model to view, or null to
    /// report the file as binary when it is not a complete supported image.
    /// </summary>
    private static ToolOutput? ReadImage(string path)
    {
        var ext = Path.GetExtension(path);
        var kind = ext.Length > 0 ? ext.ToLowerInvariant() : "no extension";
        var image = ImageFiles.TryLoad(path, out var error);
        if (image is null)
        {
            var size = new FileInfo(path).Length;
            if (size <= ImageFiles.MaxImageBytes)
                return null;
            return new ToolOutput($"Image file ({kind}, {ImageFiles.FormatSize(size)}): {error}");
        }

        return new ToolOutput(
            $"Image file ({kind}, {image.Width}×{image.Height}, {ImageFiles.FormatSize(image.ByteCount)}). " +
            "The image itself follows in the next message.",
            [image]);
    }

    /// <summary>
    /// Sniffs the start of the file, as git does: text with a UTF-16 or UTF-32 byte order mark
    /// is text, a NUL byte means binary, and so does a high share of other control bytes.
    /// </summary>
    internal static bool LooksBinary(string path)
    {
        var buffer = new byte[BinarySniffBytes];
        int read;
        using (var stream = File.OpenRead(path))
            read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);

        var sample = buffer.AsSpan(0, read);
        if (sample.StartsWith((ReadOnlySpan<byte>)[0xff, 0xfe]) || sample.StartsWith((ReadOnlySpan<byte>)[0xfe, 0xff]) ||
            sample.StartsWith((ReadOnlySpan<byte>)[0x00, 0x00, 0xfe, 0xff]))
            return false;

        if (sample.Contains((byte)0))
            return true;

        var control = 0;
        foreach (var b in sample)
        {
            if (b < 0x20 && b is not ((byte)'\t' or (byte)'\n' or (byte)'\r' or 0x0c or 0x08 or 0x1b))
                control++;
        }

        return read > 0 && control * 10 > read;
    }

    private static string RunEdit(JsonElement root)
    {
        var path = ResolvePath(JsonArgs.String(root, "", "path", "file", "filePath", "file_path", "filename"));

        // Accept multiple parameter name formats: camelCase or snake_case
        var oldText = JsonArgs.String(root, "", "oldText", "old_text", "old", "search", "find", "target");
        var newText = JsonArgs.String(root, "", "newText", "new_text", "new", "replacement", "replace", "with");
        var replaceAll = JsonArgs.Bool(root, false, "replaceAll", "replace_all");

        // Validate inputs
        if (string.IsNullOrEmpty(path)) return "Error: path is required.";
        if (string.IsNullOrEmpty(oldText)) return "Error: oldText is required and must not be empty. The text to replace must be specified.";

        if (FileAccessPolicy.Authorize(path, FileAccessKind.Write, "edit") is { } denied)
            return denied;

        if (!File.Exists(path)) return $"Error: File not found: {path}";

        // Warn (to the user only) if file is not in a git repository.
        if (!IsPathInGitRepo(path))
            WarnNotInGitRepo(path, "edit");

        var (content, encoding, preamble) = ReadTextPreservingEncoding(path);
        var newLine = DetectNewLine(content);
        oldText = NormalizeNewLines(oldText, newLine);
        newText = NormalizeNewLines(newText, newLine);
        var occurrences = CountOccurrences(content, oldText);
        
        // Check if oldText exists in the file
        if (occurrences == 0)
        {
            // Provide helpful diagnostics
            var fileName = Path.GetFileName(path);
            var oldTextLength = oldText.Length;
            var oldTextPreview = oldText.Length > 100 ? oldText[..100] + "..." : oldText;
            
            // Check for case mismatch
            if (content.Contains(oldText, StringComparison.OrdinalIgnoreCase))
                return $"Error: Text not found in {fileName} (case mismatch). The text must match exactly including case, whitespace, and line endings.\nSearched for ({oldTextLength} chars): {oldTextPreview}";
            
            // Check for whitespace differences (common issue)
            var normalizedOld = NormalizeWhitespace(oldText);
            var normalizedContent = NormalizeWhitespace(content);
            if (normalizedContent.Contains(normalizedOld, StringComparison.Ordinal))
                return $"Error: Text not found in {fileName} (whitespace/line ending mismatch). The text must match exactly including spaces, tabs, and line endings.\nSearched for ({oldTextLength} chars): {oldTextPreview}\nTip: Try copying the exact text from the file including whitespace.";
            
            return $"Error: Text not found in {fileName}. The exact text to replace was not found in the file.\nSearched for ({oldTextLength} chars): {oldTextPreview}\nTip: Use the read tool first to see the exact content and whitespace.";
        }

        if (!replaceAll && occurrences != 1)
            return $"Error: Text matched {occurrences} occurrences in {Path.GetFileName(path)}. Provide more surrounding context to identify exactly one match, or set replaceAll to true.";

        var newContent = content.Replace(oldText, newText, StringComparison.Ordinal);
        if (newContent == content)
            return $"Warning: oldText and newText are identical. No changes made to {Path.GetFileName(path)}.";

        WriteTextPreservingEncoding(path, newContent, encoding, preamble);
        return $"Edited {Path.GetFileName(path)} successfully. Replaced {occurrences} occurrence(s) of the specified text.";
    }

    private static (string Content, Encoding Encoding, byte[] Preamble) ReadTextPreservingEncoding(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var (encoding, preambleLength) = DetectEncoding(bytes);
        var preamble = bytes.AsSpan(0, preambleLength).ToArray();
        var content = encoding.GetString(bytes.AsSpan(preambleLength));
        return (content, encoding, preamble);
    }

    private static (Encoding Encoding, int PreambleLength) DetectEncoding(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 4 && bytes[0] == 0x00 && bytes[1] == 0x00 && bytes[2] == 0xfe && bytes[3] == 0xff)
            return (new UTF32Encoding(bigEndian: true, byteOrderMark: false), 4);
        if (bytes.Length >= 4 && bytes[0] == 0xff && bytes[1] == 0xfe && bytes[2] == 0x00 && bytes[3] == 0x00)
            return (new UTF32Encoding(bigEndian: false, byteOrderMark: false), 4);
        if (bytes.Length >= 3 && bytes[0] == 0xef && bytes[1] == 0xbb && bytes[2] == 0xbf)
            return (new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), 3);
        if (bytes.Length >= 2 && bytes[0] == 0xfe && bytes[1] == 0xff)
            return (new UnicodeEncoding(bigEndian: true, byteOrderMark: false), 2);
        if (bytes.Length >= 2 && bytes[0] == 0xff && bytes[1] == 0xfe)
            return (new UnicodeEncoding(bigEndian: false, byteOrderMark: false), 2);

        return (new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), 0);
    }

    private static void WriteTextPreservingEncoding(string path, string content, Encoding encoding, byte[] preamble)
    {
        var contentBytes = encoding.GetBytes(content);
        var bytes = new byte[preamble.Length + contentBytes.Length];
        preamble.CopyTo(bytes, 0);
        contentBytes.CopyTo(bytes, preamble.Length);
        File.WriteAllBytes(path, bytes);
    }

    private static string DetectNewLine(string content)
    {
        var crlfCount = 0;
        var lfCount = 0;
        var crCount = 0;

        for (var i = 0; i < content.Length; i++)
        {
            if (content[i] == '\r')
            {
                if (i + 1 < content.Length && content[i + 1] == '\n')
                {
                    crlfCount++;
                    i++;
                }
                else
                {
                    crCount++;
                }
            }
            else if (content[i] == '\n')
            {
                lfCount++;
            }
        }

        if (crlfCount == 0 && lfCount == 0 && crCount == 0)
            return Environment.NewLine;
        if (crlfCount >= lfCount && crlfCount >= crCount)
            return "\r\n";
        return lfCount >= crCount ? "\n" : "\r";
    }

    private static string NormalizeNewLines(string text, string newLine)
    {
        return text.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace("\r", "\n", StringComparison.Ordinal)
            .Replace("\n", newLine, StringComparison.Ordinal);
    }

    private static string NormalizeWhitespace(string text)
    {
        return text.Replace("\r\n", "\n").Replace("\r", "\n").Replace(" ", "").Replace("\t", "");
    }

    private static int CountOccurrences(string text, string pattern)
    {
        if (string.IsNullOrEmpty(pattern)) return 0;
        int count = 0;
        int index = 0;
        while ((index = text.IndexOf(pattern, index, StringComparison.Ordinal)) != -1)
        {
            count++;
            index += pattern.Length;
        }
        return count;
    }

    private static string RunWrite(JsonElement root)
    {
        var path = ResolvePath(JsonArgs.String(root, "", "path", "file", "filePath", "file_path", "filename"));
        var content = JsonArgs.String(root, "", "content", "text", "data", "body", "value");

        if (string.IsNullOrEmpty(path) || path == Environment.CurrentDirectory)
            return "Error: path is required.";

        if (FileAccessPolicy.Authorize(path, FileAccessKind.Write, "write") is { } denied)
            return denied;

        // Warn (to the user only) if file is not in a git repository.
        if (!IsPathInGitRepo(path))
            WarnNotInGitRepo(path, "write");

        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        File.WriteAllText(path, content);
        var successMsg = $"Wrote {path} ({content.Length} chars).";
        return successMsg;
    }

    private static string ResolvePath(string path)
    {
        if (string.IsNullOrEmpty(path)) return Environment.CurrentDirectory;
        return Path.IsPathRooted(path) ? path : Path.Combine(Environment.CurrentDirectory, path);
    }

    private static bool IsPathInGitRepo(string filePath)
    {
        try
        {
            var dir = Path.GetDirectoryName(filePath) ?? Environment.CurrentDirectory;
            
            // Walk up the directory tree looking for .git folder
            var currentDir = new DirectoryInfo(dir);
            while (currentDir != null)
            {
                if (Directory.Exists(Path.Combine(currentDir.FullName, ".git")))
                    return true;
                currentDir = currentDir.Parent;
            }
            
            return false;
        }
        catch
        {
            // If any error occurs, assume not in a git repo
            return false;
        }
    }

    private static readonly HashSet<string> _gitWarnedDirs = new(StringComparer.Ordinal);

    // Surfaces a one-time, user-facing notice when writing/editing outside a git
    // repo. Printed to the console only (never returned to the model) and shown
    // at most once per directory per process.
    private static void WarnNotInGitRepo(string filePath, string operation)
    {
        var fileName = Path.GetFileName(filePath);
        var dir = Path.GetDirectoryName(Path.GetFullPath(filePath)) ?? Environment.CurrentDirectory;

        lock (_gitWarnedDirs)
        {
            if (!_gitWarnedDirs.Add(dir))
                return;
        }

        var warning = $"⚠️  Warning: {fileName} is not in a git repository.";
        AnsiConsole.MarkupLine($"[yellow]{warning.EscapeMarkup()}[/]");
    }
}
