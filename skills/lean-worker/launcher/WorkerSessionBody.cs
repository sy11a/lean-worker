// The worker's part of the session create body (plan A1/A8, P3-04): the agent id and the model reference, set on create
// so the run client needs no --agent or -m flag (a display name there fails the run, HX-M7-session-config d), and the
// permission floor (spec P1: FloorV2, through Opencode2Runtime.PermissionFloor; every worker session carries it, a null
// floor sends no permissions key and is used only by callers that are not a worker launch).

using System.Text.Json.Nodes;

namespace LeanWorker;

internal sealed record WorkerSessionBody(string Agent, string ProviderId, string ModelId, string? Variant, JsonArray? Permissions)
{
    /// <summary>
    /// The agent every worker session runs as: opencode 2's built-in <c>build</c> agent, by id (A8).
    /// </summary>
    public const string WorkerAgent = "build";

    public void AddTo(JsonObject body)
    {
        ArgumentNullException.ThrowIfNull(body);
        body["agent"] = Agent;
        JsonObject model = new() { ["id"] = ModelId, ["providerID"] = ProviderId };
        if (Variant is not null)
        {
            model["variant"] = Variant;
        }

        body["model"] = model;
        if (Permissions is null)
        {
            return;
        }

        body["permissions"] = Permissions.DeepClone();
    }
}
