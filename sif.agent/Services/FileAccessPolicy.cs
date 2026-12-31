using System.Runtime.InteropServices;
using Spectre.Console;
using sif.agent.Services;

namespace sif.agent;

internal enum FileAccessKind
{
    Read,
    Write
}

/// <summary>
/// Result of checking a path a file tool wants to use. <see cref="Protected"/> marks writes that
/// need a fresh approval every time, because remembering them would approve more than this one.
/// </summary>
internal sealed record FileAccessAssessment(bool RequiresApproval, bool Protected, string ResolvedPath, string? Reason)
{
    public static FileAccessAssessment Allowed(string resolvedPath) => new(false, false, resolvedPath, null);
}

/// <summary>
/// Decides which paths the read, write, edit and serve tools may use without asking. The
/// working directory and the temp directory are open, except that writes into a .git
/// directory always ask: git runs hooks and config from there, and git commands run without
/// approval, so such a write would otherwise skip the shell command check. Anything else asks,
/// and can be allowed for its folder for the rest of the session. Paths are compared after
/// symlinks are resolved, so a link inside the working directory cannot lead outside it.
/// </summary>
internal static class FileAccessPolicy
{
    private const int MaxLinkHops = 40;

    private static readonly List<(string Directory, FileAccessKind Kind)> SessionGrants = [];
    private static readonly object SessionGrantsLock = new();

    private static readonly StringComparison PathComparison =
        RuntimeInformation.IsOSPlatform(OSPlatform.Windows) || RuntimeInformation.IsOSPlatform(OSPlatform.OSX)
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

    private static readonly char[] Separators = [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar];

    /// <summary>
    /// Checks the path and asks the user when needed. Returns null when the tool may go
    /// ahead, or the error to give the model when it may not.
    /// </summary>
    public static string? Authorize(string path, FileAccessKind kind, string toolName)
    {
        var workspace = Environment.CurrentDirectory;
        var assessment = Assess(path, kind, workspace, Path.GetTempPath(), IsGrantedForSession);
        if (!assessment.RequiresApproval)
            return null;

        if (PromptForApproval(assessment, path, kind, toolName))
            return null;

        var action = kind == FileAccessKind.Read ? "read" : "write to";
        return $"Error: The user did not allow {toolName} to {action} '{path}'. {assessment.Reason} " +
               $"Work inside {workspace}, or ask the user before trying this path again.";
    }

    internal static FileAccessAssessment Assess(
        string path,
        FileAccessKind kind,
        string workspaceRoot,
        string? tempRoot,
        Func<string, FileAccessKind, bool> isGranted)
    {
        var fullPath = Path.GetFullPath(path, workspaceRoot);
        var resolved = ResolveRealPath(fullPath);
        var workspace = ResolveRealPath(Path.GetFullPath(workspaceRoot));
        var viaLink = !string.Equals(resolved, fullPath, PathComparison)
            ? $" (it resolves to '{resolved}')"
            : "";

        if (kind == FileAccessKind.Write && (HasGitSegment(fullPath) || HasGitSegment(resolved)))
        {
            return new FileAccessAssessment(true, true, resolved,
                $"'{path}'{viaLink} is inside a .git directory, where hooks and config make git run code.");
        }

        if (IsUnder(resolved, workspace))
            return FileAccessAssessment.Allowed(resolved);

        if (!string.IsNullOrEmpty(tempRoot) && IsUnder(resolved, ResolveRealPath(Path.GetFullPath(tempRoot))))
            return FileAccessAssessment.Allowed(resolved);

        if (isGranted(resolved, kind))
            return FileAccessAssessment.Allowed(resolved);

        return new FileAccessAssessment(true, false, resolved,
            $"'{path}'{viaLink} is outside the working directory.");
    }

    internal static bool IsUnder(string path, string directory)
    {
        var root = directory.TrimEnd(Separators);
        if (root.Length == 0)
            return true; // The filesystem root contains everything.

        return string.Equals(path.TrimEnd(Separators), root, PathComparison) ||
               (path.StartsWith(root, PathComparison) && Separators.Contains(path[root.Length]));
    }

    /// <summary>
    /// Resolves symlinks in every part of the path that exists, including a final link whose
    /// target does not exist yet: writing through it would create that target.
    /// </summary>
    internal static string ResolveRealPath(string fullPath) => ResolveRealPath(fullPath, 0);

    private static string ResolveRealPath(string fullPath, int hops)
    {
        if (hops > MaxLinkHops)
            return fullPath;

        var root = Path.GetPathRoot(fullPath) ?? "";
        var segments = fullPath[root.Length..].Split(Separators, StringSplitOptions.RemoveEmptyEntries);
        var current = root;

        for (var i = 0; i < segments.Length; i++)
        {
            var next = Path.Combine(current, segments[i]);
            string? linkTarget = null;
            try
            {
                linkTarget = new FileInfo(next).LinkTarget;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Unreadable entries are compared as written.
            }

            if (linkTarget is not null)
            {
                var target = Path.GetFullPath(linkTarget, string.IsNullOrEmpty(current) ? root : current);
                return ResolveRealPath(Path.Combine([target, .. segments[(i + 1)..]]), hops + 1);
            }

            current = next;
        }

        return current;
    }

    private static bool HasGitSegment(string path) =>
        path.Split(Separators, StringSplitOptions.RemoveEmptyEntries)
            .Any(segment => string.Equals(segment, ".git", PathComparison));

    /// <summary>Allows a kind of access to a directory and everything under it until sif exits.</summary>
    internal static void GrantForSession(string directory, FileAccessKind kind)
    {
        var resolved = ResolveRealPath(Path.GetFullPath(directory));
        lock (SessionGrantsLock)
            SessionGrants.Add((resolved, kind));
    }

    internal static bool IsGrantedForSession(string resolvedPath, FileAccessKind kind)
    {
        lock (SessionGrantsLock)
        {
            return SessionGrants.Any(grant =>
                (grant.Kind == FileAccessKind.Write || kind == FileAccessKind.Read) &&
                IsUnder(resolvedPath, grant.Directory));
        }
    }

    private static string GrantDirectory(string resolvedPath) =>
        Directory.Exists(resolvedPath)
            ? resolvedPath
            : Path.GetDirectoryName(resolvedPath) ?? resolvedPath;

    private static bool PromptForApproval(FileAccessAssessment assessment, string path, FileAccessKind kind, string toolName)
    {
        if (Console.IsInputRedirected || Console.IsOutputRedirected)
            return false;

        var grantDirectory = GrantDirectory(assessment.ResolvedPath);
        var verb = kind == FileAccessKind.Read ? "read" : "write";
        var sessionChoice = $"Allow {verb}s in {grantDirectory} for this session";

        AnsiConsole.WriteLine();
        AnsiConsole.MarkupLine(assessment.Protected
            ? $"[red]Warning: {assessment.Reason.EscapeMarkup()}[/]"
            : $"[yellow]{assessment.Reason.EscapeMarkup()}[/]");
        AnsiConsole.MarkupLine($"[dim]{toolName.EscapeMarkup()} wants to {verb}:[/] {path.EscapeMarkup()}");

        var choices = assessment.Protected
            ? new[] { "Allow once", "Deny" }
            : new[] { "Allow once", sessionChoice, "Deny" };

        var choice = RemoteControl.Ask(
            $"Allow this {verb}?",
            $"{toolName} wants to {verb}: {path}\n{assessment.Reason}",
            assessment.Protected ? [assessment.Reason!] : [],
            choices);

        if (choice == "Deny")
            return false;

        if (choice == sessionChoice)
            GrantForSession(grantDirectory, kind);

        return true;
    }
}
