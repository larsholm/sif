namespace sif.agent.Services;

/// <summary>
/// Marks the time a prompt is reading the keyboard, so the watchers that listen for
/// Escape and steering comments during a turn leave its keys alone. Without it, an
/// approval prompt raised by a tool and the watcher both read keys, and the arrows
/// or Enter meant for the prompt could land in the watcher instead.
/// </summary>
internal static class InteractivePrompt
{
    private static int _active;

    public static bool IsActive => Volatile.Read(ref _active) > 0;

    public static T Run<T>(Func<T> prompt)
    {
        Interlocked.Increment(ref _active);
        try
        {
            return prompt();
        }
        finally
        {
            Interlocked.Decrement(ref _active);
        }
    }
}
