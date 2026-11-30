using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LeanWorker;

/// <summary>
/// The fill of a Claude Code session from its own transcript (spec C4): the tokens of the last main-chain
/// assistant call after the last <c>compact_boundary</c>. The orchestrator side; a worker's fill comes from its
/// stream (<see cref="ClaudeRuntime"/>).
/// </summary>
internal static class ClaudeTranscriptFill
{
    /// <summary>
    /// The longest line read, in characters; a longer one is skipped (a tool result, never a usage line).
    /// </summary>
    internal const int MaxLineChars = 32 * 1024 * 1024;

    private const int BufferChars = 1 << 16;

    /// <summary>
    /// Reads <paramref name="transcriptPath"/> once, front to back, a line at a time (never the whole file):
    /// <list type="bullet">
    /// <item>main chain only: entries with <c>isSidechain: true</c> are skipped;</item>
    /// <item>a main-chain <c>system</c> entry with <c>subtype: "compact_boundary"</c> drops every call before it
    /// and gives <c>compactMetadata.preTokens</c>/<c>postTokens</c> for information;</item>
    /// <item>the entries of one API call (one per content block, the same <c>message.id</c>) are one call: its
    /// last entry's usage counts, calls are never added together;</item>
    /// <item><c>message.model == "&lt;synthetic&gt;"</c> is no call;</item>
    /// <item>a line that is not a JSON object, a torn last line, or wrong value types: the line is skipped.</item>
    /// </list>
    /// Throws <see cref="LaunchException"/> for a missing file, and lets <see cref="IOException"/> and
    /// <see cref="UnauthorizedAccessException"/> out for an unreadable one.
    /// </summary>
    public static TranscriptFill Last(string transcriptPath)
    {
        if (!File.Exists(transcriptPath))
        {
            throw new LaunchException($"transcript not found: {transcriptPath}");
        }

        using FileStream stream = new(transcriptPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
        using StreamReader reader = new(stream, Json.Utf8, detectEncodingFromByteOrderMarks: true);
        return Read(reader);
    }

    /// <summary>
    /// <see cref="Last(string)"/> over an open reader.
    /// </summary>
    internal static TranscriptFill Read(TextReader reader)
    {
        Scan scan = new();
        char[] buffer = new char[BufferChars];
        StringBuilder line = new();
        bool oversize = false;
        int n;
        while ((n = reader.Read(buffer, 0, buffer.Length)) > 0)
        {
            int start = 0;
            while (start < n)
            {
                int newline = Array.IndexOf(buffer, '\n', start, n - start);
                int end = newline < 0 ? n : newline;
                if (!oversize)
                {
                    if (line.Length + (end - start) > MaxLineChars)
                    {
                        oversize = true;
                        _ = line.Clear();
                    }
                    else
                    {
                        _ = line.Append(buffer, start, end - start);
                    }
                }

                if (newline < 0)
                {
                    break;
                }

                scan.Line(oversize ? null : line.ToString());
                _ = line.Clear();
                oversize = false;
                start = newline + 1;
            }
        }

        if (oversize || line.Length > 0)
        {
            scan.Line(oversize ? null : line.ToString());
        }

        return scan.Result();
    }

    /// <summary>
    /// The state of one read: the last boundary and the calls after it.
    /// </summary>
    private sealed class Scan
    {
        private readonly HashSet<string> _callIds = new(StringComparer.Ordinal);
        private StepTokens? _tokens;
        private string? _model;
        private string? _modelEver;
        private string? _lastId;
        private long _steps;
        private bool _compacted;
        private long? _preTokens;
        private long? _postTokens;
        private long _skipped;

        public void Line(string? text)
        {
            if (text is null)
            {
                _skipped++;
                return;
            }

            // Most lines are tool results and user turns: parse only those that can be an assistant call or a boundary.
            if (!text.Contains("\"assistant\"", StringComparison.Ordinal) && !text.Contains("compact_boundary", StringComparison.Ordinal))
            {
                if (text.AsSpan().Trim().Length > 0 && !LooksLikeObject(text))
                {
                    _skipped++;
                }

                return;
            }

            JsonObject? entry;
            try { entry = JsonNode.Parse(text) as JsonObject; }
            catch (JsonException) { entry = null; }

            if (entry is null)
            {
                _skipped++;
                return;
            }

            try { Entry(entry); }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or FormatException or JsonException)
            {
                // Duplicate keys or a value of the wrong kind surface only on access.
                _skipped++;
            }
        }

        public TranscriptFill Result() =>
            new(_tokens, _model ?? _modelEver, _steps, _compacted, _preTokens, _postTokens, _skipped);

        private static bool LooksLikeObject(string text) => text.AsSpan().TrimStart().StartsWith("{", StringComparison.Ordinal);

        private void Entry(JsonObject entry)
        {
            if (entry["isSidechain"] is JsonValue side && side.GetValueKind() is JsonValueKind.True)
            {
                return;
            }

            string? type = Text(entry["type"]);
            if (type is "system" && Text(entry["subtype"]) is "compact_boundary")
            {
                Boundary(entry["compactMetadata"] as JsonObject);
                return;
            }

            if (type is not "assistant" || entry["message"] is not JsonObject message || message["usage"] is not JsonObject usage)
            {
                return;
            }

            string? model = Text(message["model"]);
            if (model is ClaudeRuntime.SyntheticModel)
            {
                return;
            }

            if (StepTokens.FromClaudeUsageStrict(usage) is not { } tokens)
            {
                _skipped++;
                return;
            }

            // One call, several entries: the call counts once and its last entry's usage stands. A message
            // without an id is a call of its own. Everything is read before any state changes, so a line skipped
            // on a late read changes nothing.
            string? id = Text(message["id"]);
            bool sameCall = id is not null && (string.Equals(id, _lastId, StringComparison.Ordinal) || _callIds.Contains(id));
            if (id is not null)
            {
                _ = _callIds.Add(id);
            }

            if (!sameCall)
            {
                _steps++;
            }

            _lastId = id;
            _tokens = tokens;
            _model = model;
            _modelEver = model ?? _modelEver;
        }

        private void Boundary(JsonObject? metadata)
        {
            // Read first: a duplicate key throws on first access, and a skipped line must change nothing.
            long? pre = Count(metadata?["preTokens"]);
            long? post = Count(metadata?["postTokens"]);
            _compacted = true;
            _preTokens = pre;
            _postTokens = post;
            _tokens = null;
            _model = null;
            _lastId = null;
            _steps = 0;
            _callIds.Clear();
        }

        private static string? Text(JsonNode? node) =>
            node is JsonValue v && v.GetValueKind() is JsonValueKind.String && v.TryGetValue(out string? s) ? s : null;

        private static long? Count(JsonNode? node) =>
            node is JsonValue v && v.GetValueKind() is JsonValueKind.Number && v.TryGetValue(out long n) && n >= 0 ? n : null;
    }
}
