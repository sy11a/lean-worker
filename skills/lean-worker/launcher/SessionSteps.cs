// The steps a create's caller shares once the server answered its create (#355 for `opencode2 orchestrator`, #364 for
// a v2 worker session): the failure set of a server step after the create (the same set for the archive itself, so a
// failed archive never replaces the step's reason), the archive of the new session (PATCH {archived: true}, confirmed
// by reading it back, #285), and the refusal of the step with a note of what became of the session (a
// LaunchRefusedException keeps its exit code, the note added to its detail; #285).

using System.Text.Json.Nodes;

namespace LeanWorker;

internal static class SessionSteps
{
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
