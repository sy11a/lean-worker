// The steps a create's caller shares once the server answered its create (#355 for `opencode2 orchestrator`, #364 for
// a v2 worker session): the confirm of the create with the archive-or-refuse of a step that fails (#366's orchestrator
// wording among the callers'), the failure set of a server step after the create (the same set for the archive itself,
// so a failed archive never replaces the step's reason), the archive of the new session (PATCH {archived: true},
// confirmed by reading it back, #285), and the refusal of the step with a note of what became of the session (a
// LaunchRefusedException keeps its exit code, the note added to its detail; #285).

using System.Text.Json.Nodes;

namespace LeanWorker;

internal static class SessionSteps
{
    /// <summary>
    /// The confirm of a create (L1, <see cref="Opencode2Api.ConfirmAsync"/>), the #355/#364 step the two creators share:
    /// the session the create answered with (<paramref name="created"/> is its answer) is confirmed against the asked-for
    /// <paramref name="id"/>, <paramref name="meta"/> and <paramref name="directory"/>, and returned. A confirm that fails
    /// (<see cref="Failure"/>) archives the answered session (its id is the one the create asked for;
    /// <see cref="ArchiveAsync"/>, read back) and refuses (<see cref="Refusal"/>), the archive's outcome noted after the
    /// reason; a session that is not this create's (<see cref="LaunchException.NotAskedFor"/>, or the create answered
    /// another id) is not archived (it may be a live one) and refuses. The messages name the metadata's role (worker
    /// session, orchestrator session) and end with the caller's wording (<paramref name="notAskedNote"/> in the
    /// not-archived refusal, <paramref name="unstartedNote"/> in both refusals).
    /// </summary>
    internal static async Task<SessionInfo> ConfirmOrArchiveAsync(Opencode2Api api, SessionInfo created, string id, SessionMeta meta, string directory,
                                                                  string notAskedNote, string unstartedNote, CancellationToken cancellationToken,
                                                                  JsonArray? floor = null)
    {
        try
        {
            return await api.ConfirmAsync(created, id, meta, directory, cancellationToken, floor).ConfigureAwait(false);
        }
        catch (Exception ex) when (Failure(ex))
        {
            string answer = $"the {meta.Role} session {ContextLine.Escape(created.Id)} the server answered the create with";
            if (ex is LaunchException { NotAskedFor: true } || !string.Equals(created.Id, id, StringComparison.Ordinal))
            {
                throw Refusal(ex, $"{answer} is not archived: {notAskedNote}, {unstartedNote}");
            }

            string archived = await ArchiveAsync(api, created.Id).ConfigureAwait(false);
            throw Refusal(ex, $"{answer} {archived}, {unstartedNote}");
        }
    }

    /// <summary>
    /// The failures of a server step after the create (#228) that archive the new session and refuse; the same set for
    /// the archive itself, so a failed archive never replaces the step's reason.
    /// </summary>
    internal static bool Failure(Exception ex) =>
        ex is LaunchException or IOException or HttpRequestException or OperationCanceledException or InvalidOperationException or UnauthorizedAccessException or ArgumentException;

    /// <summary>
    /// <c>PATCH {archived: true}</c> of the new session, confirmed by reading it back (#285: <c>GET /api/session/&lt;id&gt;</c>
    /// shows it archived): "is archived", or why not and that it is to be archived by hand (the PATCH failed, the read
    /// back failed, found nothing, or shows it not archived).
    /// </summary>
    internal static async Task<string> ArchiveAsync(Opencode2Api api, string sessionId)
    {
        try
        {
            await api.PatchSessionAsync(sessionId, new JsonObject { ["archived"] = true }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception archive) when (Failure(archive))
        {
            return $"could not be archived ({archive.Message}); archive it by hand";
        }

        try
        {
            return await api.GetSessionAsync(sessionId, CancellationToken.None).ConfigureAwait(false) switch
            {
                { Archived: true } => "is archived",
                null => "is not confirmed archived (the server answered the archive, but GET finds no such session); check it and archive it by hand",
                _ => "is not archived (the server answered the archive, but the session reads back not archived); archive it by hand",
            };
        }
        catch (Exception read) when (Failure(read))
        {
            return $"is not confirmed archived (the server answered the archive, but reading it back failed: {read.Message}); archive it by hand";
        }
    }

    /// <summary>
    /// #285: the refusal of a step after the create, with <paramref name="note"/> (what became of the new session). A
    /// <see cref="LaunchRefusedException"/> keeps its exit code (8 or 9), its fixed message and its detail, the note added
    /// to the detail; any other failure is exit 2 with the note after its message.
    /// </summary>
    internal static LaunchException Refusal(Exception ex, string note)
    {
        return ex is LaunchRefusedException refused
            ? new LaunchRefusedException(refused.ExitCode, refused.Message, refused.Detail is { } detail ? $"{detail}; {note}" : note)
            : new LaunchException($"{ex.Message}; {note}");
    }
}
