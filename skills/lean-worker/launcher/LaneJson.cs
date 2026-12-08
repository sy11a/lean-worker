// The --json document of `status --lanes` (issue #344): the same rows the plain view shows, as the
// lanes array of the status list schema (the schema itself is unchanged; a reader ignores keys it
// does not know), the runs no lane takes as `unplaced` (only when there are any), and the
// decisions array --decisions adds.

using System.Text.Json.Nodes;

namespace LeanWorker;

internal static class LaneJson
{
    public static JsonObject Document(DateTimeOffset now, List<Lane> lanes, List<StatusRow> unplaced, List<LaneDecision>? decisions)
    {
        JsonObject doc = new()
        {
            ["schema"] = StatusText.ListSchema,
            ["generated_at"] = RunStatus.Stamp(now),
            ["scope"] = "lanes",
            ["lanes"] = new JsonArray([.. lanes.Select(lane => Of(lane))]),
        };
        if (unplaced.Count > 0)
        {
            doc["unplaced"] = new JsonObject
            {
                ["count"] = unplaced.Count,
                ["runs"] = new JsonArray([.. unplaced.Select(row => Of(row))]),
            };
        }

        if (decisions is not null)
        {
            doc["decisions"] = new JsonArray([.. decisions.Select(repo => Of(repo))]);
        }

        return doc;
    }

    private static JsonObject Of(Lane lane)
    {
        return new JsonObject
        {
            ["repo"] = lane.Repo.Length > 0 ? lane.Repo : null,
            ["repo_root"] = lane.RepoRoot,
            ["lane"] = lane.Main ? "main" : Path.GetFileName(lane.Path),
            ["path"] = lane.Path,
            ["main"] = lane.Main,
            ["branch"] = lane.Branch is "-" ? null : lane.Branch,
            ["live_runs"] = lane.Runs.Count(row => row.Live),
            ["ended_runs"] = lane.Runs.Count(row => row.Ended),
            ["runs"] = new JsonArray([.. lane.Runs.Select(row => Of(row))]),
            ["owner"] = lane.Owner is { } owner ? Of(owner, lane) : null,
            ["claim"] = lane.Claim is { } claim ? Of(claim) : null,
            ["flags"] = new JsonArray([.. lane.Flags.Select(flag => (JsonNode?)JsonValue.Create(flag))]),
        };
    }

    private static JsonObject Of(StatusRow row)
    {
        JsonObject? run = row.Status?["run"] as JsonObject;
        return new JsonObject
        {
            ["id"] = row.RunId,
            ["name"] = row.Name,
            ["dir"] = row.Dir,
            ["chain_id"] = Json.Str(run, "chain_id"),
            ["round"] = StatusProbe.NumOrNull(run?["round"]),
            ["state"] = row.State,
            ["liveness"] = row.Liveness,
            ["started_at"] = Stamp(row.StartedAt),
            ["ended_at"] = Stamp(row.EndedAt),
        };
    }

    private static JsonObject Of(ClaudeRecordSource.Record owner, Lane lane)
    {
        JsonObject o = new() { ["track"] = owner.Track };
        o["session_id"] = owner.SessionId;
        o["pid"] = owner.Pid;
        o["state"] = owner.State;
        o["cwd"] = lane.OwnerCwd;
        o["cwd_match"] = lane.OwnerCwdMatch;
        o["started_at"] = Stamp(owner.StartedAt);
        return o;
    }

    private static JsonObject Of(LaneClaim claim)
    {
        return new JsonObject
        {
            ["path"] = claim.Path,
            ["mtime"] = RunStatus.Stamp(claim.Mtime),
            ["title"] = claim.Title,
            ["steps"] = new JsonArray([.. claim.Steps.Select(step => (JsonNode?)JsonValue.Create(step))]),
        };
    }

    private static JsonObject Of(LaneDecision repo)
    {
        JsonObject o = new() { ["repo"] = repo.Repo };
        if (repo.Issues is null)
        {
            o["note"] = repo.Note;
            return o;
        }

        JsonArray rows = [];
        foreach (LaneIssue issue in repo.Issues)
        {
            JsonObject row = new()
            {
                ["number"] = issue.Number,
                ["title"] = issue.Title,
                ["created_at"] = Stamp(issue.CreatedAt),
                ["triage"] = issue.Triage,
            };
            rows.Add(row);
        }

        o["issues"] = rows;
        return o;
    }

    private static JsonNode? Stamp(DateTimeOffset? at) => at is { } time ? JsonValue.Create(RunStatus.Stamp(time)) : null;
}
