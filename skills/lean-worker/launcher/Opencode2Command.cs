// `LeanWorker opencode2 install <version>`, `LeanWorker opencode2 unit [--output <file>]`, `LeanWorker opencode2
// check` (spec 0.5, S1, V3), `LeanWorker opencode2 orchestrator` (I2, I3) and `LeanWorker opencode2 succeed --track
// <t>` (spec R7): the operator's and the tick's commands for the opencode 2 server. install fills the v2 home
// (Opencode2Install); unit prints or writes the systemd user unit (UnitText), and with --sweep-timer prints the
// daily sweep's timer and service (SweepTimerText, T6); check
// runs the home and V3 checks without a server (the unit's ExecStartPre), --sweep moving the known tool-scratch
// entries out of the home first (SweepForHost, the #479 follow-up; the #493 families ride the same lists); orchestrator creates an orchestrator's
// session (OrchestratorCommand); succeed re-evaluates the succession signal under the track's succession lock
// (SuccessionCommand, slice 1: the decision and --dry-run). None runs systemctl, starts the binary or prints the
// password. A refusal exits 2 with the reason on stderr (orchestrator: 8 or 9 when the server checks refuse).

using System.Globalization;

namespace LeanWorker;

internal static class Opencode2Command
{
    public const string Usage = """
        Usage: LeanWorker opencode2 install <version>
               LeanWorker opencode2 unit [--output <file>]
               LeanWorker opencode2 unit --sweep-timer
               LeanWorker opencode2 check --home <v2 home> [--sweep]
               LeanWorker opencode2 orchestrator [--track <repo>[/<name>]] [--handoff <path>] [--model <providerID>/<modelID>]
               LeanWorker opencode2 succeed --track <repo>[/<name>] [--dry-run] [--json]

          install <version>   installs an accepted opencode 2 version (opencode-versions.json, built into the launcher)
                              into the v2 home of runtime.json's opencode2 block: the package's integrity checked
                              before unpacking, lib/<version>/, the bin/opencode link, the pinned plugin folders, the
                              global config ("update": "disable"; the off keys formatter, lsp, snapshots and
                              automations exactly false, V3), service.json (port and password, mode 600), the
                              password file and .gitconfig (your global git user.name and user.email only); never starts
                              the server
          unit                prints the systemd user unit of the server (serve --service) from runtime.json, or
                              writes it to --output <file> (mode 644); never runs systemctl
          unit --sweep-timer  prints lean-worker-sweep-runs.timer (daily, Persistent=true) and
                              lean-worker-sweep-runs.service (<launcher> sweep-runs --apply, the state directory pinned);
                              never writes, enables or starts them
          check --home <dir>  checks the v2 home and its global config (V3) for the version bin/opencode links to,
                              without a server (the unit runs it before every start); refuses unless <dir> is
                              runtime.json's v2 home; exit 0 or 2. With --sweep the known tool-scratch entries
                              (.dotnet, .nuget, .aspnet and .claude at the root; .claude.json at the root, a file —
                              named and left in place; go, goimports, go-build, uv, uv-cache, uv-rust, gh, incus
                              under .config and .cache; Microsoft, lean-worker under .cache) are moved (never
                              deleted) into the tool-scratch root first (the hand run reads
                              LEAN_WORKER_TOOL_SCRATCH from its own environment: export it set to the unit's
                              pinned root, else the sweep takes the state directory's tool-scratch), then the
                              check runs as without the flag. The policy (#493): a tool family that writes XDG
                              entries under a redirected HOME gets its names on the launcher's scratch lists —
                              incus, gh, claude and aspnet DataProtection joined dotnet and the language tooling;
                              a new family lands as a list edit, never as an outage.
          orchestrator        starts an orchestrator: after the checks of a v2 launch (exit 2, 8 or 9), creates its
                              session on the server (track: --track, else the repository's name; handoff: --handoff,
                              else <git root>/.lean-worker/handoff.md; model: --model <providerID>/<modelID>, else the
                              git root's profiles.json default profile's model when its runtime is opencode — no
                              resolvable model refuses, exit 2, before the server and the track lock) in the git root,
                              pinned in the create body and switched once more on the session after it, and prints the
                              session id and the TUI command <v2 home>/bin/opencode --server <url> -s <id>; refused
                              (exit 2) while the track has a live orchestrator session; starts no binary itself
          succeed --track <t> the external succession trigger (spec R7/R9, design §3.4; the tick drives it):
                              re-evaluates the six-part signal under the track's succession lock and decides
                              revert (the PRIMARY arm: the pending-prompt row persisted and verified, stage on the
                              listing's oldest row, commit, and the same session prompted from the handoff — the
                              plugin-covered refusal of R9's transition rule apart: the arm refuses where
                              lean-worker-reload is listed active until the plugin-obligations slice deploys the
                              hold and the revert detection, and the fallback runs there), spawn (the FALLBACK
                              ladder), skip or refuse. --dry-run stops at the decision (a standing pending-prompt
                              row is decided, not acted on) and prints it; --json shapes it for the tick
                              ({track, decision "spawn"|"skip"|"refuse"|"revert", reason, predecessor, successor,
                              resume, needsAttention, dryRun}; a revert arm that hands over to the fallback prints
                              the fallback's own object — the tick reads the last one); exit 0 done or skipped, 2
                              refused or failed (the decision object still prints with --json)
        """;

    /// <summary>
    /// Runs the subcommand in <paramref name="args"/> (after <c>opencode2</c>): 0 when done, 2 on a usage error or a
    /// refusal (the reason on <paramref name="error"/>). <paramref name="install"/>, <paramref name="unit"/> and
    /// <paramref name="check"/> are the in-process seams (default: <see cref="Opencode2Install.ForHost"/>,
    /// <see cref="UnitForHost"/>, <see cref="CheckForHost"/>; <paramref name="check"/> takes the <c>--home</c> argument
    /// and returns the checked version; <paramref name="sweep"/> is the <c>--sweep</c> leg (<see cref="SweepForHost"/>,
    /// run before the check)). <c>orchestrator</c> is <see cref="OrchestratorCommand.RunAsync"/> (its own exit
    /// codes: 0, 2, 8 or 9) with <paramref name="orchestrator"/> as its host (null: <see cref="OrchestratorCommand.ForHost"/>).
    /// <c>succeed</c> is <see cref="SuccessionCommand.RunAsync"/> (exit 0 done or skipped, 2 refused) on this host —
    /// it takes no seam here: a test gives its own host through <see cref="SuccessionCommand.RunAsync"/> directly.
    /// <c>unit --sweep-timer</c> prints the sweep's timer and service (<see cref="SweepTimerText.Build"/>) from
    /// <paramref name="sweepTimer"/> (null: <see cref="SweepTimerText.Inputs.ForHost"/>); it reads no runtime.json.
    /// </summary>
    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error,
                                           Func<Opencode2Install>? install = null, Func<UnitInputs>? unit = null, Func<string, string>? check = null,
                                           OrchestratorCommand.Host? orchestrator = null, Func<SweepTimerText.Inputs>? sweepTimer = null,
                                           Func<string, string>? sweep = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        try
        {
            if (OperatingSystem.IsWindows())
            {
                throw new LaunchException("the opencode2 commands run on Linux only");
            }

            switch (args.FirstOrDefault())
            {
                case "install" when args.Length is 2 && !args[1].StartsWith('-'):
                    {
                        Opencode2InstallResult result = await (install ?? Opencode2Install.ForHost)().RunAsync(args[1], CancellationToken.None).ConfigureAwait(false);
                        await output.WriteAsync(Report(result)).ConfigureAwait(false);
                        return 0;
                    }

                case "unit":
                    return await UnitCommandAsync(args[1..], output, unit, sweepTimer).ConfigureAwait(false);
                case "check" when args.Length >= 2:
                    return await CheckCommandAsync(args[1..], output, check, sweep).ConfigureAwait(false);

                case "orchestrator":
                    return await OrchestratorCommand.RunAsync(args[1..], output, error, orchestrator).ConfigureAwait(false);
                case "succeed":
                    return await SuccessionCommand.RunAsync(args[1..], output, error).ConfigureAwait(false);
                case "-h" or "--help" or "help":
                    {
                        await output.WriteLineAsync(Usage).ConfigureAwait(false);
                        return 0;
                    }

                default:
                    {
                        await error.WriteLineAsync(Usage).ConfigureAwait(false);
                        return 2;
                    }
            }
        }
        catch (Exception ex) when (ex is LaunchException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            await error.WriteLineAsync($"lean-worker opencode2 {ContextLine.Escape(args.FirstOrDefault() ?? string.Empty)}: {ex.Message}").ConfigureAwait(false);
            return 2;
        }
    }

    /// <summary>
    /// The <c>check</c> leg (<see cref="RunAsync"/>): <c>--home &lt;dir&gt;</c> runs the check
    /// (<paramref name="check"/>, null: <see cref="CheckForHost"/>); with a third <c>--sweep</c> argument the known
    /// tool-scratch entries are moved out of the home first (<paramref name="sweep"/>, null:
    /// <see cref="SweepForHost"/>), then the check runs as without the flag. Anything else is a usage error.
    /// </summary>
    private static async Task<int> CheckCommandAsync(string[] args, TextWriter output, Func<string, string>? check, Func<string, string>? sweep)
    {
        switch (args)
        {
            case ["--home", { Length: > 0 } home]:
                {
                    await output.WriteLineAsync(CheckedLine((check ?? CheckForHost)(home))).ConfigureAwait(false);
                    return 0;
                }

            case ["--home", { Length: > 0 } home, "--sweep"]:
                {
                    await output.WriteLineAsync((sweep ?? SweepForHost)(home)).ConfigureAwait(false);
                    await output.WriteLineAsync(CheckedLine((check ?? CheckForHost)(home))).ConfigureAwait(false);
                    return 0;
                }

            default:
                throw new LaunchException("Usage: LeanWorker opencode2 check --home <v2 home> [--sweep]");
        }
    }

    private static string CheckedLine(string version) =>
        $"opencode2 check: the v2 home and its global config pass for version {ContextLine.Escape(version)} (V3)";

    /// <summary>
    /// The unit inputs of this host: runtime.json and the v1 folders of this user, the real lean-worker config
    /// directory, the launcher's own executable (<see cref="LauncherPath"/>), and <c>NUGET_PACKAGES</c> when the caller
    /// sets it, else <c>&lt;home&gt;/.nuget/packages</c>.
    /// </summary>
    public static UnitInputs UnitForHost()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string? nuget = Environment.GetEnvironmentVariable(UnitText.NugetVariable);
        if (string.IsNullOrEmpty(nuget))
        {
            nuget = Path.IsPathFullyQualified(home)
                ? Path.Combine(home, ".nuget", "packages")
                : throw new LaunchException("the home directory is not an absolute path, so NUGET_PACKAGES cannot be set");
        }

        return new UnitInputs(RuntimeConfig.FromEnvironment(), V2Home.ThisUsersV1Folders(), ResolvedPath.Of(ConfigDir.FromEnvironment().Root), LauncherPath(), nuget, ToolScratch.RootForHost());
    }

    /// <summary>
    /// <c>opencode2 check</c> on this host (<see cref="Opencode2Runtime.CheckInstalled"/> with the shipped accepted
    /// list). It runs under the unit's environment, whose <c>HOME</c> and XDG variables point into the v2 home, so it
    /// ignores <c>HOME</c> and the four XDG variables and takes the passwd entry's home instead: runtime.json is found
    /// through <see cref="ConfigDir.OverrideVariable"/> (which the unit sets) or under that home, and the home is
    /// guarded against the v1 folders under it (a custom XDG v1 folder is guarded by the launch-time check, which reads
    /// the launching environment). <paramref name="expectedHome"/> (the unit's <c>--home</c>, the root its
    /// <c>ExecStart=</c> runs from) must resolve to the same real path as runtime.json's home, else the check refuses:
    /// runtime.json edited after the unit was generated would otherwise pass a home the server does not run from.
    /// </summary>
    public static string CheckForHost(string expectedHome) =>
        Opencode2Runtime.CheckInstalled(HomeForHost(expectedHome), OpencodeVersions.Shipped());

    /// <summary>
    /// The v2 home <c>opencode2 check</c> and <c>check --sweep</c> work on: the runtime.json and v1-folder resolution
    /// of <see cref="CheckForHost"/> (the passwd entry's home, the config through <see cref="ConfigDir.OverrideVariable"/>),
    /// plus the refusal when <paramref name="expectedHome"/> is not runtime.json's home.
    /// </summary>
    private static V2Home HomeForHost(string expectedHome)
    {
        ArgumentNullException.ThrowIfNull(expectedHome);
        if (!Path.IsPathFullyQualified(expectedHome))
        {
            throw new LaunchException($"--home must be an absolute path, got \"{ContextLine.Escape(expectedHome)}\"");
        }

        string home = (OperatingSystem.IsLinux() ? NativeMethods.PasswdHome() : null) is { } passwd && Path.IsPathFullyQualified(passwd)
            ? passwd
            : throw new LaunchException("the passwd entry has no absolute home, so opencode2 check cannot find runtime.json or the v1 folders");
        RuntimeConfig config = RuntimeConfig.Load(ConfigDir.Resolve(name => OperatorVariable(name), home), name => OperatorVariable(name), home);
        Opencode2Config server = config.Opencode2 ?? throw new LaunchException(config.Present
            ? $"opencode2 check needs the opencode2 block (with its url) in {config.File}"
            : $"opencode2 check needs {config.File} with an opencode2 block (with its url); the file does not exist");
        V2Home v2 = V2Home.Create(server.Home, home);
        string expected = ResolvedPath.Of(Path.GetFullPath(expectedHome));
        string actual = ResolvedPath.Of(v2.Root);
        if (!string.Equals(expected, actual, StringComparison.Ordinal))
        {
            throw new LaunchException($"--home {ContextLine.Escape(expectedHome)} (real path {ContextLine.Escape(expected)}) is not runtime.json's v2 home {ContextLine.Escape(server.Home)} (real path {ContextLine.Escape(actual)}): the unit runs a home the check would not cover; regenerate it with LeanWorker opencode2 unit (S1, V3)");
        }

        return v2;
    }

    /// <summary>
    /// <c>opencode2 check --sweep</c>: moves the known tool-scratch entries out of the v2 home into the scratch root
    /// (<see cref="ToolScratch.RootForHost"/>: <see cref="ToolScratch.Variable"/>, else <c>&lt;state&gt;/tool-scratch</c>),
    /// each into <c>swept/&lt;home|.config|.cache&gt;/&lt;name&gt;</c> there (so no entry meets a folder the unit creates or one
    /// of the same name from another parent) — the
    /// home root's <see cref="PluginPins.DotnetScratch"/> and #493 root tool scratch (<see cref="PluginPins.RootToolScratchFolders"/>,
    /// and <see cref="PluginPins.RootToolScratchFile"/>, a file: named and left in place for the check to judge),
    /// <c>.config/</c>'s <see cref="PluginPins.ToolScratchFolders"/>
    /// and <c>.cache/</c>'s <see cref="PluginPins.CacheToolScratch"/>. Each entry is moved
    /// (never deleted) only when it is a folder and the destination does not exist yet; anything else is left in
    /// place for the check that follows to judge. Before each move the destination is resolved
    /// (<see cref="ResolvedPath.Of"/>, the <see cref="ToolScratch.RefuseInside"/> shape) and refused unless it still
    /// lands under the resolved scratch root: a link pre-planted at <c>swept/</c> or <c>swept/&lt;origin&gt;/</c>
    /// would otherwise carry the <see cref="Directory.Move"/> to its target outside the scratch root. The scratch
    /// root is created when missing.
    /// </summary>
    public static string SweepForHost(string expectedHome)
    {
        V2Home home = HomeForHost(expectedHome);
        string root = ToolScratch.RootForHost();
        ToolScratch.RefuseInside(root, home);
        string realRoot = ResolvedPath.Of(Path.GetFullPath(root));
        Directory.CreateDirectory(root);
        List<string> moved = [];
        List<string> kept = [];
        (string Folder, string Origin, string[] Names)[] targets =
        [
            (home.Root, "home", [.. PluginPins.DotnetScratch, .. PluginPins.RootToolScratchFolders, PluginPins.RootToolScratchFile]),
            (home.ConfigHome, ".config", PluginPins.ToolScratchFolders),
            (home.CacheHome, ".cache", PluginPins.CacheToolScratch),
        ];
        foreach ((string folder, string origin, string[] names) in targets)
        {
            if (PluginPins.Entry(folder)?.Type is not EntryType.Directory)
            {
                continue;
            }

            foreach (string path in Directory.EnumerateFileSystemEntries(folder).ToArray())
            {
                string name = Path.GetFileName(path);
                if (!names.Contains(name, StringComparer.Ordinal))
                {
                    continue;
                }

                if (PluginPins.Entry(path)?.Type is not EntryType.Directory)
                {
                    kept.Add($"{origin}/{name} (not a folder, left in place)");
                }
                else if (PluginPins.Entry(Path.Combine(root, ToolScratch.SweptFolder, origin, name)) is not null)
                {
                    kept.Add($"{origin}/{name} (already swept, left in place)");
                }
                else
                {
                    string destination = Path.Combine(root, ToolScratch.SweptFolder, origin, name);
                    // The per-destination RefuseInside shape (a link pre-planted at swept/ or swept/<origin>/ would
                    // otherwise carry the move to its target outside the scratch root): resolved, the destination
                    // must still be at or under the resolved root, else the sweep refuses (fail closed, nothing moved).
                    string realDestination = ResolvedPath.Of(Path.GetFullPath(destination));
                    if (!ResolvedPath.IsAtOrUnder(realDestination, realRoot))
                    {
                        throw new LaunchException($"the sweep destination {ContextLine.Escape(destination)} (real path {ContextLine.Escape(realDestination)}) is not under the tool-scratch root {ContextLine.Escape(root)} (real path {ContextLine.Escape(realRoot)}); remove the symlink there and run the sweep again (nothing is moved through a link)");
                    }

                    _ = Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    Directory.Move(path, destination);
                    moved.Add($"{origin}/{name}");
                }
            }
        }

        string movedPart = moved.Count is 0 ? "nothing" : string.Join(", ", moved);
        string keptPart = kept.Count is 0 ? string.Empty : $"; kept in the home: {string.Join(", ", kept)}";
        return $"opencode2 check --sweep: moved {movedPart} into {ContextLine.Escape(root)}{keptPart} (nothing deleted; the check follows)";
    }

    /// <summary>
    /// The launcher's own executable (plan G18): the apphost <c>LeanWorker</c> next to the running assembly, else the
    /// process's path when it is that apphost, resolved to its real path (<see cref="ResolvedPath.Of"/>: the unit pins
    /// the file, not a link to it). Throws <see cref="LaunchException"/> when neither is found (a run through
    /// <c>dotnet LeanWorker.dll</c> with no apphost).
    /// </summary>
    public static string LauncherPath()
    {
        string beside = Path.Combine(AppContext.BaseDirectory, "LeanWorker");
        if (PluginPins.Entry(beside) is { Type: EntryType.Regular })
        {
            return ResolvedPath.Of(beside);
        }

        return Environment.ProcessPath is { } process && string.Equals(Path.GetFileName(process), "LeanWorker", StringComparison.Ordinal)
            ? ResolvedPath.Of(process)
            : throw new LaunchException($"the launcher's own executable is not found ({ContextLine.Escape(beside)} is missing), so {UnitText.LauncherVariable} cannot be set; build the launcher with its apphost");
    }

    /// <summary>
    /// A variable of this process's environment, except <c>HOME</c> and the <c>XDG_</c> ones, which the unit points
    /// into the v2 home (<see cref="CheckForHost"/>).
    /// </summary>
    private static string? OperatorVariable(string name) =>
        name is "HOME" || name.StartsWith("XDG_", StringComparison.Ordinal) ? null : Environment.GetEnvironmentVariable(name);

    /// <summary>
    /// <c>unit --sweep-timer</c>: the sweep's timer and service (<see cref="SweepTimerText.Build"/>, from
    /// <paramref name="sweepTimer"/>, null: this host's), printed only; any other <c>unit</c> call: the server's unit
    /// (<see cref="UnitAsync"/>, from <paramref name="unit"/>, null: <see cref="UnitForHost"/>).
    /// </summary>
    private static async Task<int> UnitCommandAsync(string[] args, TextWriter output, Func<UnitInputs>? unit, Func<SweepTimerText.Inputs>? sweepTimer)
    {
        if (args is ["--sweep-timer"])
        {
            await output.WriteAsync(SweepTimerText.Build((sweepTimer ?? SweepTimerText.Inputs.ForHost)())).ConfigureAwait(false);
            return 0;
        }

        return await UnitAsync(args, output, (unit ?? UnitForHost)()).ConfigureAwait(false);
    }

    private static async Task<int> UnitAsync(string[] args, TextWriter output, UnitInputs inputs)
    {
        string? file = null;
        if (args.Length is 2 && args[0] is "--output" && args[1].Length > 0)
        {
            file = Path.GetFullPath(args[1]);
        }
        else if (args.Length is not 0)
        {
            throw new LaunchException("usage: LeanWorker opencode2 unit [--output <file>]");
        }

        Opencode2Config server = inputs.Config.Opencode2 ?? throw new LaunchException(inputs.Config.Present
            ? $"the unit needs the opencode2 block (with its url) in {inputs.Config.File}"
            : $"the unit needs {inputs.Config.File} with an opencode2 block (with its url); the file does not exist");
        V2Home home = V2Home.Create(server.Home, inputs.V1Folders);
        string text = UnitText.Build(home, inputs.ConfigDir, inputs.Launcher, inputs.NugetPackages, inputs.ToolScratchRoot);
        if (file is null)
        {
            await output.WriteAsync(text).ConfigureAwait(false);
            return 0;
        }

        if (OperatingSystem.IsWindows())
        {
            throw new LaunchException("the opencode2 commands run on Linux only");
        }

        V2HomeFiles.WriteAtomic(file, Json.Utf8.GetBytes(text), V2HomeFiles.Mode644);
        await output.WriteLineAsync($"wrote {ContextLine.Escape(file)} (the unit {server.Unit}); then: systemctl --user daemon-reload && systemctl --user enable --now {server.Unit}").ConfigureAwait(false);
        return 0;
    }

    private static string Report(Opencode2InstallResult r)
    {
        string unit = r.Unit;
        System.Text.StringBuilder b = new();
        b.Append(CultureInfo.InvariantCulture, $"opencode2 install {ContextLine.Escape(r.Version)}: done\n");
        b.Append(CultureInfo.InvariantCulture, $"  home      {ContextLine.Escape(r.Home)}\n");
        b.Append(CultureInfo.InvariantCulture, $"  package   {ContextLine.Escape(r.Lib)} (integrity checked before unpacking)\n");
        b.Append(CultureInfo.InvariantCulture, $"  binary    {ContextLine.Escape(r.Binary)} -> {ContextLine.Escape(r.BinaryTarget)}\n");
        if (r.Plugins.Count is 0)
        {
            b.Append("  plugins   none pinned for this version\n");
        }

        foreach ((string name, string folder, string hash) in r.Plugins)
        {
            b.Append(CultureInfo.InvariantCulture, $"  plugin    {name} {ContextLine.Escape(folder)} ({hash})\n");
        }

        b.Append(CultureInfo.InvariantCulture, $"  config    {ContextLine.Escape(r.ConfigFile)} (update disabled, mode 600)\n");
        if (r.Compaction is { } compaction)
        {
            // R5 (plan G17): the install log records the string and what it was computed from.
            b.Append(CultureInfo.InvariantCulture, $"  compact   {compaction.Describe()}\n");
        }
        b.Append(CultureInfo.InvariantCulture, $"  service   {ContextLine.Escape(r.ServiceFile)} (port {r.Port}, password {(r.PasswordKept ? "kept" : "created")}, mode 600)\n");
        b.Append(CultureInfo.InvariantCulture, $"  password  {ContextLine.Escape(r.PasswordFile)} (the clients' copy, mode 600)\n");
        b.Append(CultureInfo.InvariantCulture, $"  git       {ContextLine.Escape(r.GitConfig)} (user.name and user.email only)\n");
        b.Append(CultureInfo.InvariantCulture, $"next: LeanWorker opencode2 unit --output ~/.config/systemd/user/{unit}, then systemctl --user daemon-reload && systemctl --user enable --now {unit} (restart it after a reinstall)\n");
        return b.ToString();
    }
}
