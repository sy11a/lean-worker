using System.Text.Json.Nodes;

namespace LeanWorker;

/// <summary>
/// What `status` asks of the opencode 2 server (spec T1-T4): raw reads it checks per field itself (every answer is
/// untrusted input), the live events of <c>--watch</c>, and the two watch actions (L4's interrupt, K3's synthetic steer).
/// <see cref="Opencode2Api"/> is the real one (every call through the verified connection, bounded in size and time); a
/// unit test gives a fake.
/// </summary>
internal interface IStatusServer : IDisposable
{
    /// <summary>
    /// <c>GET <paramref name="pathAndQuery"/></c>: the answer parsed (strict JSON, at most <see cref="Opencode2Api.MaxBody"/>
    /// bytes), null for a 404. Any other failure throws <see cref="LaunchException"/> (or its subclass for a server that
    /// does not answer); <paramref name="what"/> names the call in messages.
    /// </summary>
    Task<JsonNode?> GetAsync(string pathAndQuery, string what, CancellationToken cancellationToken);

    /// <summary>
    /// Teaches the connection the project context the caller holds for session <paramref name="id"/> (the watch
    /// action's target: its row's answer named it, and the action's fresh connection learned nothing), so the
    /// session-scoped reads that follow on it are scoped (M2's re-check, the interrupt, the steer). The real server
    /// keeps the learned map; this default models a fake that keeps none: its reads go without the header, the
    /// pre-scoping shape.
    /// </summary>
    void Seed(string id, string? project) => _ = (id, project);

    /// <summary>
    /// <c>GET /api/event</c>, as <see cref="ISessionApi.EventsAsync"/>.
    /// </summary>
    IAsyncEnumerable<JsonObject> EventsAsync(CancellationToken cancellationToken);

    /// <summary>
    /// <c>POST /api/session/&lt;id&gt;/interrupt</c> (L4, <see cref="V2Stop"/>'s request): its <c>interrupted</c> flag.
    /// </summary>
    Task<bool> InterruptAsync(string id, CancellationToken cancellationToken);

    /// <summary>
    /// <c>POST /api/session/&lt;id&gt;/synthetic</c> <c>{id, text, delivery: "steer"}</c> (K3).
    /// </summary>
    Task SteerAsync(string id, string inputId, string text, CancellationToken cancellationToken);
}
