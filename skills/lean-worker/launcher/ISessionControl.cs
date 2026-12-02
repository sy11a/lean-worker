using System.Text.Json.Nodes;

namespace LeanWorker;

/// <summary>
/// The calls of the cap's final turn on a v2 worker session (spec W2): the seam of <see cref="V2FinalTurn"/>.
/// <see cref="Opencode2Api"/> is the real one (every call through the verified connection); a unit test gives a fake.
/// </summary>
internal interface ISessionControl
{
    /// <summary>
    /// <c>PATCH /api/session/&lt;id&gt;</c> with <paramref name="body"/> (<c>metadata</c> or <c>permissions</c>); any
    /// answer but 204 or 200 throws.
    /// </summary>
    Task PatchSessionAsync(string id, JsonObject body, CancellationToken cancellationToken);

    /// <summary>
    /// <c>POST /api/session/&lt;id&gt;/synthetic</c> <c>{id, text, delivery: "steer"}</c> (K5: the same input id never
    /// starts a second turn); any answer but 200 throws.
    /// </summary>
    Task SteerAsync(string id, string inputId, string text, CancellationToken cancellationToken);
}
