// The exit discipline of the session verbs (docs/spec/lw-runs-waits.md, U6, A4): which failures a
// verb reports as a refusal, and the one stderr line the refusal prints — the vocabulary the
// dispatcher needs, so `lw run` and `lw wait` cannot drift apart. Every other exception escapes.

namespace LeanWorker;

internal static class VerbExit
{
    /// <summary>
    /// Whether <paramref name="ex"/> is one of the failures a session verb reports as a refusal
    /// (exit 2): the verb refused, or the store, a unit, a file or the terminal fought back.
    /// </summary>
    internal static bool Refusable(Exception ex)
    {
        return ex is LaunchException or IOException or UnauthorizedAccessException
            or System.Text.Json.JsonException or InvalidOperationException
            or System.ComponentModel.Win32Exception or NativeCallException;
    }

    /// <summary>
    /// The verb's one refusal line: the reason, cleaned for the terminal.
    /// </summary>
    internal static string Refusal(string verb, Exception ex) => $"lean-worker {verb}: {TerminalText.Clean(ex.Message, 300)}";
}
