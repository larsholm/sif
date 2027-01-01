using System.Text;

namespace sif.agent;

internal sealed record SkillFile(string Name, string Path, string Content);

internal static class SkillStore
{
    private const string SkillsDirName = "skills";
    private const string sifDirName = ".sif";
    private const string SkillFileName = "SKILL.md";
    private const int MaxDescriptionLength = 1024;

    public static IReadOnlyList<SkillFile> Load()
    {
        var files = new List<SkillFile>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var root in GetSkillRoots())
        {
            foreach (var path in EnumerateSkillFiles(root))
            {
                var fullPath = Path.GetFullPath(path);
                if (!seen.Add(fullPath))
                    continue;

                try
                {
                    var content = File.ReadAllText(fullPath).Trim();
                    if (content.Length == 0)
                        continue;

                    files.Add(new SkillFile(GetSkillName(fullPath), fullPath, content));
                }
                catch
                {
                    // Ignore unreadable skill files so a single bad file does not block startup.
                }
            }
        }

        return files
            .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(s => s.Path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>
    /// Lets the model read the listed skills without asking, also those outside the
    /// working directory. A SKILL.md can refer to files next to it, so its folder is included.
    /// </summary>
    public static void AllowReading(IReadOnlyList<SkillFile> skills)
    {
        foreach (var skill in skills)
        {
            var isFolder = Path.GetFileName(skill.Path).Equals(SkillFileName, StringComparison.OrdinalIgnoreCase);
            FileAccessPolicy.GrantForSession(isFolder ? Path.GetDirectoryName(skill.Path)! : skill.Path, FileAccessKind.Read);
        }
    }

    /// <summary>
    /// Adds the skills to the system prompt. When the model <paramref name="canRead"/> files,
    /// only their names, paths and descriptions are listed; otherwise their full text is included.
    /// </summary>
    public static string BuildSystemPrompt(string? basePrompt, IReadOnlyList<SkillFile> skills, bool canRead)
    {
        var sb = new StringBuilder();

        if (!string.IsNullOrWhiteSpace(basePrompt))
            sb.AppendLine(basePrompt.Trim());

        if (skills.Count == 0)
            return sb.ToString().TrimEnd();

        if (sb.Length > 0)
            sb.AppendLine();

        if (canRead)
        {
            sb.AppendLine("Skills are files with instructions for certain kinds of tasks. When a skill's description matches the user's request, " +
                          "read its file with 'read' before you start, and follow it. Read it again if its text is no longer in the conversation.");
            foreach (var skill in skills)
                sb.AppendLine($"- {skill.Name} ({skill.Path}): {GetDescription(skill.Content)}");
            return sb.ToString().TrimEnd();
        }

        sb.AppendLine("Additional skill files are available. Follow them when their description or instructions match the user's request.");
        sb.AppendLine();

        foreach (var skill in skills)
        {
            sb.AppendLine($"<skill name=\"{EscapeAttribute(skill.Name)}\" path=\"{EscapeAttribute(skill.Path)}\">");
            sb.AppendLine(skill.Content);
            sb.AppendLine("</skill>");
            sb.AppendLine();
        }

        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// The description from the YAML front matter, or else the first line of text.
    /// </summary>
    internal static string GetDescription(string content)
    {
        var lines = content.ReplaceLineEndings("\n").Split('\n');
        var bodyStart = 0;
        var description = "";
        if (lines[0].Trim() == "---" && Array.FindIndex(lines, 1, line => line.Trim() == "---") is > 0 and var end)
        {
            bodyStart = end + 1;
            var start = Array.FindIndex(lines, 1, end - 1, line => line.StartsWith("description:", StringComparison.OrdinalIgnoreCase));
            if (start > 0)
            {
                // The value can continue on indented lines, with or without a block marker.
                var first = lines[start]["description:".Length..].Trim();
                if (first is ">" or ">-" or ">+" or "|" or "|-" or "|+")
                    first = "";
                var rest = lines[(start + 1)..end].TakeWhile(line => line.Length == 0 || char.IsWhiteSpace(line[0]));
                description = string.Join(' ', rest.Prepend(first).Select(line => line.Trim()).Where(line => line.Length > 0));
                if (description.Length >= 2 && description[0] is '"' or '\'' && description[^1] == description[0])
                    description = description[1..^1];
            }
        }

        if (description.Length == 0)
            description = lines.Skip(bodyStart).Select(line => line.Trim().TrimStart('#').Trim()).FirstOrDefault(line => line.Length > 0) ?? "";

        return description.Length <= MaxDescriptionLength ? description : description[..MaxDescriptionLength] + "...";
    }

    private static IEnumerable<string> GetSkillRoots()
    {
        foreach (var projectRoot in GetProjectSkillRoots(Environment.CurrentDirectory))
            yield return projectRoot;

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home))
            yield return Path.Combine(home, sifDirName, SkillsDirName);
    }

    private static IEnumerable<string> GetProjectSkillRoots(string startDirectory)
    {
        var current = new DirectoryInfo(startDirectory);
        while (current != null)
        {
            yield return Path.Combine(current.FullName, sifDirName, SkillsDirName);
            current = current.Parent;
        }
    }

    private static IEnumerable<string> EnumerateSkillFiles(string root)
    {
        if (!Directory.Exists(root))
            yield break;

        foreach (var file in Directory.EnumerateFiles(root, "*.md", SearchOption.TopDirectoryOnly))
            yield return file;

        foreach (var file in Directory.EnumerateFiles(root, SkillFileName, SearchOption.AllDirectories))
            yield return file;
    }

    private static string GetSkillName(string path)
    {
        var fileName = Path.GetFileName(path);
        if (fileName.Equals(SkillFileName, StringComparison.OrdinalIgnoreCase))
            return Path.GetFileName(Path.GetDirectoryName(path)!) ?? Path.GetFileNameWithoutExtension(path);

        return Path.GetFileNameWithoutExtension(path);
    }

    private static string EscapeAttribute(string value)
    {
        return value
            .Replace("&", "&amp;")
            .Replace("\"", "&quot;")
            .Replace("<", "&lt;")
            .Replace(">", "&gt;");
    }
}
