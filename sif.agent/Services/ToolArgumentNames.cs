namespace sif.agent.Services;

/// <summary>
/// The names accepted for each tool argument. Models do not always use the name in
/// the schema, and the call shown to the user must match the one that runs.
/// </summary>
internal static class ToolArgumentNames
{
    public static readonly string[] Path = ["path", "file", "filePath", "file_path", "filename"];
    public static readonly string[] Command = ["command", "cmd", "script", "shell", "input"];
    public static readonly string[] Timeout = ["timeout", "timeoutSeconds", "timeout_seconds", "seconds"];
    public static readonly string[] SkipLines = ["skiplines", "skipLines", "skip_lines", "skip", "offset"];
    public static readonly string[] LineLimit = ["limit", "lines", "maxLines", "max_lines", "max"];
    public static readonly string[] OldText = ["oldText", "old_text", "old", "search", "find", "target"];
    public static readonly string[] NewText = ["newText", "new_text", "new", "replacement", "replace", "with"];
    public static readonly string[] ReplaceAll = ["replaceAll", "replace_all"];
    public static readonly string[] Content = ["content", "text", "data", "body", "value"];
}
