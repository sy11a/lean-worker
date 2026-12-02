using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// One run of the reload plugin's TypeScript runner (<c>tests/LeanWorker.Tests/reload/reload-runner.ts</c>) for
/// <see cref="ReloadPluginTests"/>: a temp v2 home with the shipped <c>lean-worker-reload</c> copied into
/// <c>plugins/</c> (the plugin takes the v2 home, and so its service.json, from its own folder), a worktree, a folder
/// outside it and a scratch folder; <c>node --experimental-strip-types --no-warnings</c> runs every case once, each one
/// JSON line <c>{name, ok, message}</c>, kept by name in <see cref="Results"/>.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class ReloadRun : IAsyncLifetime
{
    private readonly TempDirs _dirs = new();
    private readonly Dictionary<string, (bool Ok, string? Message)> _results = new(StringComparer.Ordinal);

    /// <summary>
    /// Every case of the run by name: passed, and the failure's text.
    /// </summary>
    public IReadOnlyDictionary<string, (bool Ok, string? Message)> Results => _results;

    public async ValueTask InitializeAsync()
    {
        RequireNode();
        string home = ResolvedPath.Of(_dirs.Create("lw-reload-home"));
        string scratch = ResolvedPath.Of(_dirs.Create("lw-reload-scratch"));
        _ = V2Fixture.InstallPlugin(home, V2WorkerChecks.ReloadName);
        JsonObject fixture = new()
        {
            ["plugin"] = Path.Combine(home, "plugins", V2WorkerChecks.ReloadName, "index.ts"),
            ["home"] = home,
            ["worktree"] = ResolvedPath.Of(_dirs.Create("lw-reload-wt")),
            ["outside"] = ResolvedPath.Of(_dirs.Create("lw-reload-out")),
            ["scratch"] = scratch,
        };
        string file = Path.Combine(scratch, "fixture.json");
        CancellationToken token = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(file, fixture.ToJsonString(), token);
        string runner = Path.Combine(GuardRig.RepoRoot(), "tests", "LeanWorker.Tests", "reload", "reload-runner.ts");
        ProcessStartInfo psi = new("node") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (string arg in (string[])["--experimental-strip-types", "--no-warnings", runner, file])
        {
            psi.ArgumentList.Add(arg);
        }

        using Process p = Process.Start(psi) ?? throw new InvalidOperationException("could not start node");
        Task<string> stdout = p.StandardOutput.ReadToEndAsync(token);
        Task<string> stderr = p.StandardError.ReadToEndAsync(token);
        await p.WaitForExitAsync(token);
        string output = await stdout;
        if (p.ExitCode is not 0)
        {
            throw new InvalidOperationException("the reload runner exited " + p.ExitCode.ToString(CultureInfo.InvariantCulture) + "\n" + await stderr + "\n" + output);
        }

        foreach (string line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            using JsonDocument doc = JsonDocument.Parse(line);
            string name = doc.RootElement.GetProperty("name").GetString()!;
            string? message = doc.RootElement.TryGetProperty("message", out JsonElement m) && m.ValueKind is JsonValueKind.String ? m.GetString() : null;
            Assert.False(_results.ContainsKey(name), "the case " + name + " ran twice");
            _results[name] = (doc.RootElement.GetProperty("ok").GetBoolean(), message);
        }
    }

    public ValueTask DisposeAsync()
    {
        _dirs.Dispose();
        return ValueTask.CompletedTask;
    }

    private static void RequireNode()
    {
        try
        {
            using Process p = Process.Start(new ProcessStartInfo("node", "--version") { RedirectStandardOutput = true, UseShellExecute = false })!;
            p.WaitForExit();
        }
        catch (Exception e)
        {
            throw new InvalidOperationException("node is required on PATH to run ReloadPluginTests", e);
        }
    }
}
