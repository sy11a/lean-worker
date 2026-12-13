using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The scene of the verify pipeline rows (epic #326, slice 4, Z60-Z67): a <see cref="RepoRig"/> (a temp git repository, a
/// temp operator home) plus an operator <c>verify-presets.json</c> that adds a <c>probe</c> family of host-runnable presets
/// (sh one-liners that write the argv they got to a file in <see cref="Probe"/>, so a row can see what a step ran). The
/// shipped presets (dotnet, rust) are never run: they would build the repository. Process-global (the environment, the
/// current directory): use only in the "launcher-process-state" collection.
/// </summary>
[UnsupportedOSPlatform("windows")]
internal sealed class VerifyPipelineRig : IDisposable
{
    private readonly string _cwd = Directory.GetCurrentDirectory();

    private VerifyPipelineRig(RepoRig rig)
    {
        Rig = rig;
        Probe = rig.Dirs.Create("lw-probe");
        string userFile = Path.Combine(rig.Config, VerifyPresets.FileName);
        File.WriteAllText(userFile, ProbePresets.Replace("OUT", Probe, StringComparison.Ordinal));
        Presets = VerifyPresets.Load(RepoRig.Shipped(VerifyPresets.FileName), userFile);
    }

    public RepoRig Rig { get; }

    /// <summary>
    /// The shipped presets plus the operator's probe family.
    /// </summary>
    public VerifyPresets Presets { get; }

    /// <summary>
    /// Where the probe presets write the argv their step got (<c>&lt;preset&gt;.args</c>, one argument a line).
    /// </summary>
    public string Probe { get; }

    public string Repo => Rig.Repo;

    public static async Task<VerifyPipelineRig> CreateAsync()
    {
        VerifyPipelineRig rig = new(await RepoRig.CreateAsync());
        // The configuration folder is the rig's own file, not a change of the repository's: keep it out of the delta.
        string exclude = Path.Combine(rig.Repo, ".git", "info", "exclude");
        _ = Directory.CreateDirectory(Path.GetDirectoryName(exclude)!);
        await File.AppendAllTextAsync(exclude, ".lean-worker/\n", TestContext.Current.CancellationToken);
        return rig;
    }

    public void Dispose()
    {
        Directory.SetCurrentDirectory(_cwd);
        Rig.Dispose();
    }

    /// <summary>
    /// Whether the probe step of that preset ran.
    /// </summary>
    public bool Ran(string preset) => File.Exists(Path.Combine(Probe, preset + ".args"));

    /// <summary>
    /// What the probe step of that preset was given, one argument a line (the step must have run).
    /// </summary>
    public string[] Args(string preset) =>
        Ran(preset) ? File.ReadAllLines(Path.Combine(Probe, preset + ".args")) : throw new InvalidOperationException($"the step {preset} did not run");

    public RepoRegistry Registry() => RepoRegistry.Load(Rig.RegistryFile, Rig.Roles, Presets);

    /// <summary>
    /// Writes <c>{"schema": 1, <paramref name="body"/>}</c> in the repository and reads it against the probe presets.
    /// </summary>
    public async Task<RepoConfig> ReadAsync(string body, bool checkClasses = false)
    {
        Rig.WriteDoc(body);
        return await RepoConfig.ReadAsync(Rig.Repo, Rig.Roles, Presets, Registry(), checkClasses) ?? throw new InvalidOperationException("no config read");
    }

    /// <summary>
    /// The verb's internals over a config already read: exit code, stdout lines and the report (null without <paramref name="report"/>).
    /// </summary>
    public async Task<VerifyResult> RunAsync(RepoConfig config, string tier, string? baseRef = null, bool report = true, string? root = null)
    {
        string? outFile = report ? Path.Combine(Rig.Dirs.Create("lw-out"), "inbox", "verify-report.json") : null;
        await using StringWriter output = new();
        int code = await VerifyCommand.RunAsync(config, root ?? Rig.Repo, tier, baseRef, outFile, output);
        string[] lines = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        JsonObject? doc = outFile is not null && File.Exists(outFile) ? JsonNode.Parse(await File.ReadAllTextAsync(outFile, TestContext.Current.CancellationToken))!.AsObject() : null;
        return new VerifyResult(code, lines, doc, outFile);
    }

    /// <summary>
    /// The verb as the command line gives it (<c>LeanWorker verify ...</c>), run from the repository.
    /// </summary>
    public async Task<(int Code, string Stdout)> VerbAsync(params string[] args)
    {
        Directory.SetCurrentDirectory(Repo);
        await using StringWriter output = new();
        int code = await VerifyCommand.RunAsync(args, output);
        return (code, output.ToString());
    }

    /// <summary>
    /// Commits the working tree (everything but the configuration folder).
    /// </summary>
    public async Task CommitAllAsync(string message)
    {
        await GitAsync("add", "-A", "--", ".", ":!.lean-worker");
        await GitAsync("-c", "user.name=T", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", "commit", "-m", message);
    }

    public async Task GitAsync(params string[] args)
    {
        Git.Result result = await Git.RunResultAsync(Repo, args) ?? throw new InvalidOperationException("git did not run");
        Assert.True(result.ExitCode is 0, $"git {string.Join(' ', args)} failed: {result.Stderr}");
    }

    public void WriteFile(string relative, string text = "x\n")
    {
        string path = Path.Combine(Repo, relative);
        _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    // The probe family: every preset's argv is a sh one-liner (host-runnable anywhere the launcher is). The args a step got
    // land in OUT/<preset>.args. probe-lock is a repository-scope lock (the shipped locks are machine-scope).
    private const string ProbePresets = """
        {
          "schema": 1,
          "locks": { "probe-lock": { "scope": "repository" } },
          "families": {
            "probe": {
              "required": ["probe-test", "probe-fmt"],
              "presets": {
                "probe-test": {
                  "argv": ["sh", "-c", "for a in \"$@\"; do echo \"$a\"; done > OUT/probe-test.args", "probe"],
                  "tiers": ["fast", "full"], "affected": null, "failure": "blocking", "report": "exit-code",
                  "commands": ["Bash(probe-test:*)"], "lock": "probe-lock",
                  "sandbox": { "network": "none", "writes": [] }, "sandboxed": false
                },
                "probe-fmt": {
                  "argv": ["sh", "-c", "for a in \"$@\"; do echo \"$a\"; done > OUT/probe-fmt.args", "probe", "--whole"],
                  "tiers": ["fast", "full"],
                  "affected": { "argv": ["sh", "-c", "for a in \"$@\"; do echo \"$a\"; done > OUT/probe-fmt.args", "probe", "--only", "{files}"] },
                  "failure": "blocking", "report": "exit-code",
                  "commands": ["Bash(probe-fmt:*)"], "lock": "dotnet",
                  "sandbox": { "network": "none", "writes": [] }, "sandboxed": false
                },
                "probe-fail": {
                  "argv": ["sh", "-c", "echo boom-output; exit 3"],
                  "tiers": ["fast", "full"], "affected": null, "failure": "blocking", "report": "exit-code",
                  "commands": ["Bash(probe-fail:*)"], "lock": null,
                  "sandbox": { "network": "none", "writes": [] }, "sandboxed": false
                },
                "probe-warn": {
                  "argv": ["sh", "-c", "echo warn-output; exit 4"],
                  "tiers": ["fast", "full"], "affected": null, "failure": "warning", "report": "text",
                  "commands": ["Bash(probe-warn:*)"], "lock": null,
                  "sandbox": { "network": "none", "writes": [] }, "sandboxed": false
                },
                "probe-ok": {
                  "argv": ["sh", "-c", "echo fine > OUT/probe-ok.args"],
                  "tiers": ["fast", "full"], "affected": null, "failure": "blocking", "report": "exit-code",
                  "commands": ["Bash(probe-ok:*)"], "lock": null,
                  "sandbox": { "network": "none", "writes": [] }, "sandboxed": false
                },
                "probe-full-only": {
                  "argv": ["sh", "-c", "echo full > OUT/probe-full-only.args"],
                  "tiers": ["full"], "affected": null, "failure": "blocking", "report": "exit-code",
                  "commands": ["Bash(probe-full-only:*)"], "lock": null,
                  "sandbox": { "network": "none", "writes": [] }, "sandboxed": false
                },
                "probe-nostart": {
                  "argv": ["/nonexistent-lw-dir/no-such-binary"],
                  "tiers": ["fast", "full"], "affected": null, "failure": "blocking", "report": "exit-code",
                  "commands": ["Bash(probe-nostart:*)"], "lock": null,
                  "sandbox": { "network": "none", "writes": [] }, "sandboxed": false
                },
                "probe-sandboxed": {
                  "argv": ["sh", "-c", "echo ran > OUT/probe-sandboxed.args"],
                  "tiers": ["fast", "full"], "affected": null, "failure": "blocking", "report": "exit-code",
                  "commands": ["Bash(probe-sandboxed:*)"], "lock": null,
                  "sandbox": { "network": "none", "writes": [] }, "sandboxed": true
                }
              }
            }
          }
        }
        """;
}
