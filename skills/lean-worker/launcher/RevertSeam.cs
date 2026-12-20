// The three revert routes of a session on 2.4.2 (spec L5), the #491 slice 1's seam: stage, commit, clear. The busy
// 409 is classified here (`SessionBusyError`, the `_tag` shape `V2Call.Answer.Tag` already reads) so the verb's arm
// can ride it out; a 409 that names another conflict is not busy.

using System.Net;

namespace LeanWorker;

/// <summary>
/// The three revert routes of a session on 2.4.2 (spec L5), session-scoped like every session call (L6's project
/// header comes free through the client's learned map): <c>POST /api/session/&lt;id&gt;/revert/stage</c> with
/// <c>{messageID}</c> (200, the answer's <c>Session.Revert</c>), <c>POST …/revert/commit</c> (204, through the
/// caller's <c>expectNoContent</c> rule) and <c>DELETE …/revert</c> (204, the clear of a staged boundary). The
/// busy 409 (<c>SessionBusyError</c>) is listed for the stage and the commit; the clear's answer is 204 and no 409
/// is listed for it — the outcome is typed the same way all the same, so a caller can ride a clear out too.
/// </summary>
internal static class RevertSeam
{
    /// <summary>
    /// The 409 body's <c>_tag</c> the busy answer names (the openapi fixture's <c>SessionBusyErrorEncoded</c>). A
    /// 409 whose body names another conflict (the synthetic-input conflict of HX-K5 c) is NOT busy: refused.
    /// </summary>
    public const string BusyTag = "SessionBusyError";

    /// <summary>
    /// Whether a 409 is the busy one: the tag names <see cref="BusyTag"/>, or names nothing the body could be read
    /// from (the shape is measured, not the body's presence — a tagless 409 on a revert route is the busy error
    /// whose body was not read).
    /// </summary>
    public static bool IsBusy(string? tag) => tag is null || string.Equals(tag, BusyTag, StringComparison.Ordinal);

    /// <summary>
    /// The typed outcome of an HTTP status the seam's methods branch on.
    /// </summary>
    public static RevertResult Of(HttpStatusCode status, string what, string? tag)
    {
        if (status is HttpStatusCode.Conflict)
        {
            return IsBusy(tag)
                ? RevertResult.Busy(BusyText(what, tag))
                : RevertResult.Refused(BusyText(what, tag));
        }

        return RevertResult.Refused($"{what} answered HTTP {V2Call.Code(status)}{(tag is { } t ? $" ({ContextLine.Escape(t)})" : string.Empty)}");
    }

    private static string BusyText(string what, string? tag) =>
        $"{what} answered the busy 409 ({(tag is null ? "the body named no tag" : ContextLine.Escape(tag))})";
}
