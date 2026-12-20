// The staged boundary a revert stage answers (spec R9, L5; the #491 slice 1): Session.Revert of the 2.4.2 openapi,
// as the #491 probe measured it — {messageID, files: []}.

using System.Text.Json.Nodes;

namespace LeanWorker;

/// <summary>
/// The <c>Session.Revert</c> a stage answer holds (2.4.2's shape, measured on the #491 probe:
/// <c>{messageID, files: []}</c>): the staged boundary's target message id (required — an answer without it is a
/// shape error) and the files array (read leniently; the probe saw an empty one and no
/// <c>partID</c>/<c>snapshot</c> machinery without file state worth snapshotting).
/// </summary>
internal sealed record SessionRevert(string MessageId, JsonArray? Files)
{
    /// <summary>
    /// The <c>Session.Revert</c> in <paramref name="node"/>; a missing or empty <c>messageID</c> is a shape error
    /// naming <paramref name="what"/> (the call it came from).
    /// </summary>
    public static SessionRevert Read(JsonNode? node, string what)
    {
        if (node is not JsonObject o || Json.Str(o, "messageID") is not { Length: > 0 } messageId)
        {
            throw SessionInfo.Bad(what, "the staged revert has no \"messageID\"");
        }

        return new SessionRevert(messageId, o["files"] as JsonArray);
    }
}
