// The sessionctl store as lean-worker's verbs and view see it (docs/spec/lw-runs-waits.md): the
// paths under <state>/sessionctl/ (O1), the store preconditions both verbs check (U5: lean-worker
// never creates the store, sessionctl initiates it), the exclusive-create stamp write (U2; A2's
// wait records use the same discipline: UTF-8 JSON, mode 0600, temp + link(2), EEXIST = name
// taken, a link at the path refused) and the store's config.json (G2: missing = the defaults
// stand, malformed = skipped with one log line, a link at the path = refused).

using System.Globalization;
using System.Text.Json.Nodes;

namespace LeanWorker;

internal static class SessionCtl
{
    /// <summary>
    /// The waits deadline default when <c>config.json</c> is missing or unusable (G2): the number
    /// G2's own file documents, 30 minutes.
    /// </summary>
    public static readonly TimeSpan BuiltInWaitsDefault = TimeSpan.FromMinutes(30);

    public const string StoreName = "sessionctl";
    public const string LaunchesName = "launches";
    public const string WaitsName = "waits";
    public const string OutboxName = "outbox";
    public const string BinName = "bin";
    public const string ConfigName = "config.json";
    public const string SnapshotName = "snapshot.json";
    public const string EdgeName = "lw-edge";

    private const UnixFileMode FileMode600 = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    /// <summary>
    /// The store root under the state directory <paramref name="stateRoot"/>; null when no state
    /// directory is known (T6's rule gave none).
    /// </summary>
    public static string? Root(string? stateRoot) => stateRoot is null ? null : Path.Combine(stateRoot, StoreName);

    /// <summary>
    /// The store root the verbs need (U5, O1): the state directory the environment gives, then the
    /// store under it; a refusal when no state directory is known.
    /// </summary>
    public static string RequireRoot(Func<string, string?> env)
    {
        string? state = StatusIndex.StateRoot(env);
        return Root(state) ?? throw new LaunchException(
            $"no state directory is known ({StatusIndex.StateDirVariable}, XDG_STATE_HOME and HOME give no absolute path), so there is no sessionctl store; "
            + "install or enable sessionctl");
    }

    /// <summary>
    /// Why the verbs refuse when the store is not there (U5, O1): the path and what to do.
    /// </summary>
    public static string MissingMessage(string path) => $"{path} is missing; install or enable sessionctl (lean-worker never creates the store)";

    /// <summary>
    /// U5, in order: the store root and every named folder must exist as real directories (never a
    /// link, O1). Nothing is created: each refusal names the path and says to install or enable
    /// sessionctl.
    /// </summary>
    public static void CheckStore(string root, params string[] folders)
    {
        CheckDir(root);
        foreach (string folder in folders)
        {
            CheckDir(Path.Combine(root, folder));
        }
    }

    private static void CheckDir(string path)
    {
        bool link = StatusFile.IsLink(path);
        string problem = (link, Directory.Exists(path)) switch
        {
            (true, _) => $"{path} is a link, not a real directory (O1's no-links rule); install or enable sessionctl",
            (_, true) => string.Empty,
            _ => MissingMessage(path),
        };
        if (problem.Length is 0)
        {
            return;
        }

        throw new LaunchException(problem);
    }

    /// <summary>
    /// The wait deadline a verb defaults to (G2): the store's <c>config.json</c> read by the
    /// launcher's config-layer rules — missing or malformed: the built-in default stands (malformed
    /// with one line on <paramref name="log"/>), a link at the path: refused. The built-in default
    /// is the number G2's file documents, 30 minutes.
    /// </summary>
    public static TimeSpan LoadWaitsDefault(string root, TextWriter log)
    {
        string file = Path.Combine(root, ConfigName);
        if (StatusFile.IsLink(file))
        {
            throw new LaunchException($"{file} is a link; sessionctl's config must be a regular file (O1's no-links rule)");
        }

        if (!File.Exists(file))
        {
            return BuiltInWaitsDefault;
        }

        string text;
        try
        {
            text = ContextLine.Read(file, optional: false) ?? throw new LaunchException($"{file} is empty");
        }
        catch (Exception ex) when (ex is LaunchException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return Skip(log, file, ex.Message);
        }

        try
        {
            return ParseWaitsDefault(text, file);
        }
        catch (Exception ex) when (ex is LaunchException or InvalidOperationException or FormatException or ArgumentException
                                  or System.Text.Json.JsonException)
        {
            return Skip(log, file, ex.Message);
        }
    }

    private static TimeSpan Skip(TextWriter log, string file, string reason)
    {
        try
        {
            log.WriteLine($"sessionctl: {file} is not usable ({TerminalText.Clean(reason, 300)}); the waits default stands (30m)");
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // A closed error stream loses the log line; the default stands either way.
        }

        return BuiltInWaitsDefault;
    }

    /// <summary>
    /// Parses and validates <c>config.json</c> (G2): strict JSON, schema 1, keys
    /// <c>schema</c>/<c>waits</c>, <c>waits.default</c> a duration ("30m"). Any failure is a
    /// <see cref="LaunchException"/> naming the file and the rule.
    /// </summary>
    public static TimeSpan ParseWaitsDefault(string text, string file)
    {
        JsonObject doc = ContextLine.SchemaOneDocument(text, file, ["schema", "waits"]);
        TimeSpan value = BuiltInWaitsDefault;
        if (!doc.ContainsKey("waits"))
        {
            return value;
        }

        if (doc["waits"] is not JsonObject waits)
        {
            throw new LaunchException($"{file}: waits must be an object, got {ContextLine.Kind(doc["waits"])}");
        }

        ContextLine.RejectUnknown(waits.Select(kv => kv.Key), ["default"], file, "waits");
        if (!waits.ContainsKey("default"))
        {
            return value;
        }

        if (waits["default"] is not JsonValue v || v.GetValueKind() is not System.Text.Json.JsonValueKind.String || !v.TryGetValue(out string? s))
        {
            throw new LaunchException($"{file}: waits.default must be a duration string such as \"30m\", got {ContextLine.Shown(waits["default"])}");
        }

        return StatusOptions.ParseDuration(s, "waits.default");
    }

    /// <summary>
    /// The id of a store record (a stamp's run id, U2; a wait's waitId, A2): <paramref name="prefix"/>,
    /// the local-time stamp of the second and four hex digits (bare second-resolution stamps collided
    /// under S3's 4-unit bursts).
    /// </summary>
    public static string RecordId(char prefix, DateTimeOffset localNow) =>
        string.Create(CultureInfo.InvariantCulture, $"{prefix}{localNow:yyyyMMddTHHmmss}-{Guid.NewGuid().ToString("N")[..4]}");

    /// <summary>
    /// The fields every store record carries behind its identity fields (U2 for a launch stamp, A2
    /// for a wait record): the deadline (a declaration, RFC 3339 UTC), the note and the creation
    /// time, appended in this order so every record reads the same.
    /// </summary>
    public static void AddRecordTail(JsonObject record, DateTimeOffset deadline, string? note, DateTimeOffset createdAt)
    {
        record["deadline"] = RunStatus.Stamp(deadline);
        record["note"] = note;
        record["createdAt"] = RunStatus.Stamp(createdAt);
    }

    /// <summary>
    /// Writes <paramref name="doc"/> as UTF-8 JSON to <paramref name="folder"/>/<paramref name="fileName"/> by
    /// exclusive create (U2): the bytes go to a temp sibling made with mode 0600 in the same folder, then
    /// <c>link(2)</c> puts them on the final name in one step. False when an entry is at the name already (a file,
    /// a folder, a link, a dangling one too — EEXIST loses the race); the temp is deleted whatever happened. True
    /// when the name now holds the document. Throws <see cref="IOException"/> when the write or the link fails for
    /// another reason.
    /// </summary>
    public static bool WriteNew(string folder, string fileName, JsonObject doc)
    {
        byte[] bytes = Json.Utf8.GetBytes(doc.ToJsonString(Json.Indented));
        string temp = Path.Combine(folder, ".tmp-" + Guid.NewGuid().ToString("N"));
        try
        {
            WriteTemp(temp, bytes);
            return NativeMethods.LinkExclusive(temp, Path.Combine(folder, fileName));
        }
        finally
        {
            try { File.Delete(temp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// The temp sibling of the stamp (mode 0600 on Unix), bytes written and closed.
    /// </summary>
    private static void WriteTemp(string temp, byte[] bytes)
    {
        FileStreamOptions options = new() { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = FileMode600;
        }

        using FileStream fs = new(temp, options);
        fs.Write(bytes);
    }

    /// <summary>
    /// Deletes the entry at <paramref name="path"/> best effort (the stamp of a launch that failed,
    /// U4): a link is never followed, a failure is swallowed.
    /// </summary>
    public static void DeleteQuiet(string path)
    {
        try
        {
            if (!StatusFile.IsLink(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // The tick's reconciliation (G3) heals a stamp that stayed.
        }
    }
}
