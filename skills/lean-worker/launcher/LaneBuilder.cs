// The mutable lane of `status --lanes` (issue #344) under construction; a <see cref="Lane"/> once
// every field is set.

namespace LeanWorker;

internal sealed class LaneBuilder(string path, string? repoRoot, string repo, bool main)
{
    public string Path { get; } = path;

    public string? RepoRoot { get; } = repoRoot;

    public string Repo { get; } = repo;

    public bool Main { get; } = main;

    public string Branch { get; set; } = "-";

    public List<StatusRow> Runs { get; } = [];

    public ClaudeRecordSource.Record? Owner { get; set; }

    public string? OwnerCwd { get; set; }

    public bool? OwnerCwdMatch { get; set; }

    public LaneClaim? Claim { get; set; }

    public List<string> Flags { get; } = [];

    /// <summary>
    /// Takes <paramref name="record"/> as the lane's owner when it is newer than the one taken.
    /// </summary>
    public void Own(ClaudeRecordSource.Record record)
    {
        DateTimeOffset started = record.StartedAt ?? DateTimeOffset.MinValue;
        if (Owner is not null && started <= (Owner.StartedAt ?? DateTimeOffset.MinValue))
        {
            return;
        }

        Owner = record;
    }

    public Lane Built() => new(Path, RepoRoot, Repo, Main, Branch, Runs, Owner, OwnerCwd, OwnerCwdMatch, Claim, Flags);
}
