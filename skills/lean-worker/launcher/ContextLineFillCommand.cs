using System.Globalization;
using System.Text.Json.Nodes;

namespace LeanWorker;

/// <summary>
/// <c>context-line fill --transcript &lt;path&gt; [--model &lt;provider/model&gt;] [--json]</c> (spec C4): the fill
/// of a Claude Code session from its own transcript, over the <c>window</c> of the model's
/// <c>context-line.json</c> entry, against the line <c>context-line</c> resolves. The model is --model (a Claude
/// family alias resolved through the price book), else "anthropic/" + the transcript's last model id. An invalid
/// file (C3), a missing or unreadable transcript, no model, and no window (C5) exit 2 as <c>context-line</c> does:
/// {"error": ...} on stdout with --json, the message on stderr without.
/// </summary>
internal static class ContextLineFillCommand
{
    private static readonly CultureInfo _ic = CultureInfo.InvariantCulture;

    /// <summary>
    /// Runs the sub-form with its parsed flags (<c>--json</c> a boolean). A wrong option throws
    /// <see cref="LaunchException"/>, as <c>context-line</c>'s own do.
    /// </summary>
    public static int Run(Dictionary<string, string?> flags, TextWriter stdout, TextWriter stderr, Func<ConfigDir> configDir, string shippedFile)
    {
        string transcript = Transcript(flags);
        bool json = flags.ContainsKey("--json");
        string? message;
        try
        {
            Reading reading = Read(flags, transcript, configDir, shippedFile, json);
            stdout.WriteLine(json ? ToJson(reading) : ToText(reading));
            return 0;
        }
        catch (LaunchException ex) { message = ex.Message; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            message = $"transcript unreadable: {transcript}: {ex.Message}";
        }

        if (json)
        {
            stdout.WriteLine(new JsonObject { ["error"] = message }.ToJsonString());
        }
        else
        {
            stderr.WriteLine(message);
        }

        return 2;
    }

    /// <summary>
    /// The transcript path, after the options are checked.
    /// </summary>
    private static string Transcript(Dictionary<string, string?> flags)
    {
        string? unknown = flags.Keys.FirstOrDefault(k => k is not ("--json" or "--model" or "--transcript"));
        if (unknown is not null)
        {
            throw new LaunchException($"unknown option '{unknown}' (see --help)");
        }

        if (flags.GetValueOrDefault("--model") is { Length: 0 })
        {
            throw new LaunchException("--model needs a provider/model");
        }

        return flags.GetValueOrDefault("--transcript") is { Length: > 0 } transcript
            ? transcript
            : throw new LaunchException("context-line fill needs --transcript <path>");
    }

    private static Reading Read(Dictionary<string, string?> flags, string transcript, Func<ConfigDir> configDir, string shippedFile, bool json)
    {
        ContextLine line;
        try { line = ContextLine.Load(configDir(), shippedFile); }
        catch (LaunchException ex) when (!json) { throw new LaunchException($"context-line.json invalid: {ex.Message}"); }

        TranscriptFill read = ClaudeTranscriptFill.Last(transcript);
        string key = ModelKey(flags, read);
        ContextLineResolution resolved = line.Resolve(key);
        return ModelLimits.Resolve(runtime: null, resolved).Divisor is { } window
            ? new Reading(key, read, resolved, window)
            : throw FillGauge.UnknownLimit(key);
    }

    /// <summary>
    /// The "provider/model" the fill is read for: --model with a Claude family alias resolved through the price
    /// book, else "anthropic/" + the transcript's last model id.
    /// </summary>
    private static string ModelKey(Dictionary<string, string?> flags, TranscriptFill read)
    {
        if (flags.GetValueOrDefault("--model") is not { } model)
        {
            return read.Model is { Length: > 0 } id
                ? FillGauge.Key("anthropic", id)
                : throw new LaunchException("no model in the transcript (no assistant call): name one with --model <provider/model>");
        }

        int slash = model.IndexOf('/', StringComparison.Ordinal);
        if (slash <= 0 || !PriceBook.IsAlias(model[(slash + 1)..]))
        {
            return model;
        }

        string provider = model[..slash];
        return FillGauge.Key(provider, Commands.LoadPrices(flags).ResolveAlias(provider, model[(slash + 1)..]));
    }

    private static string ToJson(Reading r)
    {
        return new JsonObject
        {
            ["schema"] = 1,
            ["model"] = r.Key,
            ["tokens"] = r.Read.Tokens?.Sum,
            ["window"] = r.Window,
            ["share"] = r.Share is { } s ? Math.Round(s, 4, MidpointRounding.AwayFromZero) : null,
            ["line"] = r.Line.Line,
            ["source"] = new JsonObject { ["line"] = r.Line.LineSource, ["window"] = r.Line.WindowSource },
            ["at_or_above_line"] = r.AtOrAboveLine,
            ["compacted_before"] = r.Read.CompactedBefore,
            ["compacted_after"] = r.Read.CompactedAfter,
            ["steps_since_compaction"] = r.Read.StepsSinceCompaction,
        }.ToJsonString();
    }

    /// <summary>
    /// One line: "fill 23% (231000 / 1000000) line 40% anthropic/claude-opus-5-5", or "fill - (no step since the
    /// compaction ...)" with no call since it, "fill - (no step yet; ...)" with no compaction and no call;
    /// " at or above the line" is appended when it is.
    /// </summary>
    private static string ToText(Reading r)
    {
        string fill = r.Read.Tokens is { } tokens && r.Share is { } share
            ? $"fill {Percent(share, "0")} ({tokens.Sum.ToString(_ic)} / {r.Window.ToString(_ic)})"
            : $"fill - ({NoStep(r.Read)}; window {r.Window.ToString(_ic)})";
        string mark = r.AtOrAboveLine is true ? " at or above the line" : string.Empty;
        return $"{fill} line {Percent(r.Line.Line, "0.##")} {ContextLine.Escape(r.Key)}{mark}";
    }

    /// <summary>
    /// Why there is no fill: no call since the compaction (with its tokens before, when known), or no call at all.
    /// </summary>
    private static string NoStep(TranscriptFill read)
    {
        if (!read.Compacted)
        {
            return "no step yet";
        }

        return read.CompactedBefore is { } pre
            ? $"no step since the compaction at {pre.ToString(_ic)} tokens"
            : "no step since the compaction";
    }

    private static string Percent(double share, string format) => (share * 100).ToString(format, _ic) + "%";

    /// <summary>
    /// A transcript's reading for <paramref name="Key"/>: the share is null with no call since the compaction.
    /// </summary>
    private sealed record Reading(string Key, TranscriptFill Read, ContextLineResolution Line, long Window)
    {
        public double? Share => Read.Tokens is { } t ? (double)t.Sum / Window : null;

        public bool? AtOrAboveLine => Share is { } s ? s >= Line.Line : null;
    }
}
