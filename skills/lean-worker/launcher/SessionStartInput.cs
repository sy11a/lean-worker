// The input of the Claude Code SessionStart hook (spec T5, SessionStartHook): one JSON object on stdin with session_id,
// transcript_path, cwd and source. It is untrusted: at most MaxInput bytes are read, the JSON is strict
// (StatusFile.ParseObject: no duplicate key, valid UTF-16, bounded depth), and each field is checked on its own: the
// session id is 1 to 128 characters of [A-Za-z0-9._-] (required), the paths absolute, at most 4096 characters, without
// control characters (a refused one is dropped with a warning), the source at most 32 characters of the id set.

using System.Text.Json.Nodes;

namespace LeanWorker;

/// <summary>
/// The hook input's fields, each checked (null when absent or refused).
/// </summary>
internal sealed record SessionStartInput(string SessionId, string? TranscriptPath, string? Cwd, string? Source)
{
    /// <summary>
    /// The most bytes of hook input read.
    /// </summary>
    public const int MaxInput = 64 * 1024;

    /// <summary>
    /// The longest <c>source</c> kept (information only).
    /// </summary>
    private const int MaxSource = 32;

    /// <summary>
    /// The hook input read from <paramref name="stream"/>; a <see cref="LaunchException"/> when it is too large, not a
    /// JSON object or has no usable session id; a refused optional field goes to <paramref name="warn"/>.
    /// </summary>
    public static SessionStartInput Read(Stream stream, Action<string> warn)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(warn);
        byte[] buffer = new byte[MaxInput + 1];
        int total = StreamRead.ReadFully(stream, buffer);
        if (total > MaxInput)
        {
            throw new LaunchException($"no record: the hook input is larger than {MaxInput / 1024} KiB");
        }

        if (total is 0 || StatusFile.ParseObject(buffer[..total], out _) is not { } o)
        {
            throw new LaunchException("no record: the hook input is not a JSON object");
        }

        string session = ServerSession.Str(o, "session_id", ServerSession.MaxId) is { } id && PlainId(id)
            ? id
            : throw new LaunchException("no record: the hook input has no usable session_id");
        return new SessionStartInput(session, PathField(o, "transcript_path", warn), PathField(o, "cwd", warn),
            ServerSession.Str(o, "source", MaxSource) is { } s && PlainId(s) ? s : null);
    }

    private static string? PathField(JsonObject o, string key, Action<string> warn)
    {
        if (o[key] is null)
        {
            return null;
        }

        if (ServerSession.Str(o, key, ServerSession.MaxPath) is { } path && PlainPath(path))
        {
            return path;
        }

        warn($"the hook input's {key} is not an absolute path of at most {ServerSession.MaxPath} characters without control characters; ignored");
        return null;
    }

    /// <summary>
    /// An id of <c>[A-Za-z0-9._-]</c> (a session id, a boot id).
    /// </summary>
    public static bool PlainId(string value) =>
        value is { Length: > 0 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');

    /// <summary>
    /// An absolute path without control characters.
    /// </summary>
    public static bool PlainPath(string value) =>
        value is { Length: > 0 } && !value.Any(c => char.IsControl(c)) && Path.IsPathFullyQualified(value);
}
