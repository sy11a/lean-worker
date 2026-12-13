// The wake of a v2 run (spec K1, K2, plan G13, G16): the one message the launcher sends the owner track when a run ends.
// Its id is "msg_lw" + the first 24 hex digits (lower case) of SHA-256 of "<track>/<run>" (SessionMeta.MessageId, the
// digits of the worker session's id), the same on every retry, so a second post with it never starts a second turn
// (MEASURED.md HX-K5-wake-succession b). Its text names the verdict (the run's status), the exit code, the report path
// and the refused actions ({action, resources} as the result block lists them: at most Refusals.MaxItems items, each
// text cut at Refusals.MaxText, the rest counted, exactly as summary.json bounds them), plus one fixed line for the
// review policy's verdict when the launch reviewed a change (Z74). Nothing else goes in: no task
// text, no environment value, no password; the whole text is cut at MaxText characters so it always fits one argv
// entry of msg-relay.

using System.Globalization;
using System.Text;

namespace LeanWorker;

internal sealed record Wake(string Id, string Track, string Run, string Status, int ExitCode, string ReportPath, IReadOnlyList<string> Refused, string? ModelLine = null, string? ReviewLine = null)
{
    /// <summary>
    /// The longest text sent (characters): well under Linux's 128 KiB limit for one argument (msg-relay's
    /// <c>--text</c>).
    /// </summary>
    public const int MaxText = 32 * 1024;

    /// <summary>
    /// The line that ends a text cut at <see cref="MaxText"/>.
    /// </summary>
    public const string CutLine = "... (cut; the full list is in summary.json)";

    /// <summary>
    /// The wake of the run in <paramref name="runDir"/> (its run id is the folder's name) owned by
    /// <paramref name="track"/>: its status, the launcher's exit code, the refused actions' result-block lines
    /// (<see cref="Outcome.RefusedLines"/>), when the launch fell back down its chain the model line (Z53), and when
    /// it reviewed a change the review policy's verdict line (Z74).
    /// </summary>
    public static Wake For(string track, string runDir, string status, int exitCode, IReadOnlyList<string> refused, string? modelLine = null, string? reviewLine = null)
    {
        ArgumentNullException.ThrowIfNull(track);
        ArgumentNullException.ThrowIfNull(runDir);
        ArgumentNullException.ThrowIfNull(status);
        ArgumentNullException.ThrowIfNull(refused);
        string full = Path.GetFullPath(runDir);
        string run = Path.GetFileName(Path.TrimEndingDirectorySeparator(full));
        return new Wake(IdOf(track, run), track, run, status, exitCode, Path.Combine(full, "report.md"), refused, modelLine, reviewLine);
    }

    /// <summary>
    /// K2: <c>msg_lw</c> + the first 24 hex digits (lower case) of SHA-256 of <c>&lt;track&gt;/&lt;run&gt;</c>.
    /// </summary>
    public static string IdOf(string track, string run) => SessionMeta.MessageId(track, run);

    /// <summary>
    /// The message: the run, its verdict and exit code, the report path, then the refused actions when there are any;
    /// at most <see cref="MaxText"/> characters (a longer one ends in <see cref="CutLine"/>).
    /// </summary>
    public string Text()
    {
        StringBuilder text = new();
        // The track and the report path (its runs root comes from the operator) are escaped like the refused lines, so
        // neither can start a line of its own in the text (review P3-09 m8).
        _ = text.Append(CultureInfo.InvariantCulture, $"lean-worker run {Run} (track {ContextLine.Escape(Track)}) ended: {Status}, exit {ExitCode}\n");
        _ = text.Append(CultureInfo.InvariantCulture, $"report: {ContextLine.Escape(ReportPath)}\n");
        if (ModelLine is { Length: > 0 } model)
        {
            // Z53: the model that ran and why, when the launch fell back down its chain.
            _ = text.Append(CultureInfo.InvariantCulture, $"model: {ContextLine.Escape(model)}\n");
        }

        if (ReviewLine is { Length: > 0 } review)
        {
            // Z74: the review policy's verdict (missing, major-open, clean) — a change pushed by hand reads its
            // review state here; the counts only, never a finding's text (the report carries those).
            _ = text.Append(CultureInfo.InvariantCulture, $"{ContextLine.Escape(review)}\n");
        }

        bool cut = false;
        if (Refused.Count > 0)
        {
            _ = text.Append("refused actions:\n");
            foreach (string line in Refused)
            {
                string item = "- " + line + "\n";
                if (text.Length + item.Length + CutLine.Length + 1 > MaxText)
                {
                    cut = true;
                    break;
                }

                _ = text.Append(item);
            }
        }

        if (cut)
        {
            _ = text.Append(CutLine).Append('\n');
        }
        else if (text.Length + CutLine.Length + 1 > MaxText)
        {
            // The whole text is cut at MaxText whatever the lines above hold (the review line included), so it
            // always fits one argv entry of msg-relay; it ends in the cut line within the bound.
            text.Length = MaxText - CutLine.Length - 1;
            _ = text.Append(CutLine).Append('\n');
        }

        return text.ToString().TrimEnd('\n');
    }
}
