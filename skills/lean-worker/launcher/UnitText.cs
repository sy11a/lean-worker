// Spec S1: the systemd user unit of the opencode 2 server, generated from runtime.json by `LeanWorker opencode2 unit`
// and written by nothing else. The server runs as `<home>/bin/opencode serve --service`: it reads its port and
// password from <home>/.config/opencode/service.json (mode 600, written by `opencode2 install`), so the unit carries no
// password variable and no EnvironmentFile, and a tool shell under the server sees neither (plan G2, section 9); it
// unsets the password, config override and code-injection variables it could inherit (V2Home.ClearedVariables), and
// runs `LeanWorker opencode2 check --home <home>` before every start (V3). The unit is never installed, enabled or started from here (no systemctl).

using System.Text;

namespace LeanWorker;

internal static class UnitText
{
    /// <summary>
    /// The server's memory cap (S1).
    /// </summary>
    public const string MemoryMax = "8G";

    /// <summary>
    /// The variable the plugins read the operator's lean-worker config directory from (plan G18).
    /// </summary>
    public const string ConfigDirVariable = ConfigDir.OverrideVariable;

    /// <summary>
    /// The variable the plugins read the launcher's own path from (plan G18).
    /// </summary>
    public const string LauncherVariable = "LEAN_WORKER_BIN";

    /// <summary>
    /// The package cache a worker's restore uses (operator ruling G2: the real cache, restored by the orchestrator).
    /// </summary>
    public const string NugetVariable = "NUGET_PACKAGES";

    /// <summary>
    /// The server's shell variable: the user manager would otherwise pass on the login shell (fish, zsh, ...), and the
    /// guard's <c>'\''</c> quoting holds only in a POSIX shell.
    /// </summary>
    public const string ShellVariable = "SHELL";

    /// <summary>
    /// The shell the unit pins (<see cref="ShellVariable"/>).
    /// </summary>
    public const string ServerShell = "/bin/bash";

    /// <summary>
    /// The variable that gives git the number of environment config pairs (<see cref="V2Home.ServerGitPins"/>).
    /// </summary>
    public const string GitConfigCountVariable = "GIT_CONFIG_COUNT";

    // The prefix of a git pin's value variable; only such a variable may be written with an empty value.
    private const string GitConfigValuePrefix = "GIT_CONFIG_VALUE_";

    /// <summary>
    /// The variables a unit must never set: the server reads its password from <c>service.json</c> only.
    /// </summary>
    public static readonly string[] PasswordVariables = ["OPENCODE_PASSWORD", "OPENCODE_SERVER_PASSWORD"];

    /// <summary>
    /// The unit text for the v2 home <paramref name="home"/>: <c>[Unit]</c> Description; <c>[Service]</c>
    /// <c>Type=exec</c>, <c>ExecStartPre=&lt;launcher&gt; opencode2 check --home &lt;home&gt;</c> (the home and V3 checks
    /// before every start, a restart after a crash included; refused unless the home is runtime.json's),
    /// <c>ExecStart=&lt;home&gt;/bin/opencode serve --service</c> (the same root),
    /// <c>WorkingDirectory=&lt;home&gt;</c>, one <c>Environment=</c> per variable of <see cref="V2Home.Environment"/>
    /// (which runs the home check first; the five isolated variables, <c>OPENCODE_DISABLE_AUTOUPDATE=true</c> and the
    /// <see cref="V2Home.ProjectConfigSwitches"/>, the <see cref="V2Home.CodeLoadSwitches"/> and
    /// <c>GIT_CONFIG_GLOBAL</c>), then <see cref="ConfigDirVariable"/>
    /// = <paramref name="configDir"/>, <see cref="LauncherVariable"/> = <paramref name="launcher"/>,
    /// <see cref="NugetVariable"/> = <paramref name="nugetPackages"/>, <c>SHELL=/bin/bash</c>, the server's git pins
    /// (<c>GIT_CONFIG_COUNT</c> = the number of <see cref="V2Home.ServerGitPins"/> in place of the home's <c>0</c>, then
    /// <c>GIT_CONFIG_KEY_n</c>/<c>GIT_CONFIG_VALUE_n</c> for each), <c>UnsetEnvironment=</c> with the
    /// <see cref="V2Home.ClearedVariables"/> (the user manager's environment may carry them), <c>Restart=on-failure</c>,
    /// <c>MemoryMax=</c><see cref="MemoryMax"/>; <c>[Install]</c> <c>WantedBy=default.target</c>. The tool-scratch root
    /// <paramref name="toolScratchRoot"/> (#479 follow-up) is pinned as <see cref="ToolScratch.Variable"/> and the
    /// language tooling variables (GOCACHE, GOMODCACHE, GOPATH, GOENV, GOPLSCACHE, UV_CACHE_DIR, UV_PYTHON_INSTALL_DIR,
    /// UV_TOOL_DIR, DOTNET_CLI_HOME) point at folders under it (a root inside the v2 home or a v1 folder is refused) (<see cref="ToolScratch.UnitVariables"/>), outside the v2 home; a second
    /// <c>ExecStartPre=/bin/mkdir -p</c> creates them before every start (<see cref="ToolScratch.UnitDirectories"/>).
    /// Every path and value
    /// must be made of <c>A-Z a-z 0-9 / . _ @ + -</c> only (no quoting, no specifier <c>%</c>, no <c>$</c>, space, quote,
    /// backslash or line break), and the three paths plain absolute paths (no <c>.</c> or <c>..</c> part); anything else throws <see cref="LaunchException"/>.
    /// </summary>
    public static string Build(V2Home home, string configDir, string launcher, string nugetPackages, string toolScratchRoot)
    {
        ArgumentNullException.ThrowIfNull(home);
        string root = Path.TrimEndingDirectorySeparator(home.Root);
        List<(string Name, string Value)> variables = Variables(home, configDir, launcher, nugetPackages, toolScratchRoot);
        string scratch = AbsolutePath(toolScratchRoot, ToolScratch.Variable);
        ToolScratch.RefuseInside(scratch, home);

        if (variables.Exists(v => PasswordVariables.Contains(v.Name, StringComparer.Ordinal) || V2Home.ClearedVariables.Contains(v.Name, StringComparer.Ordinal)))
        {
            throw new LaunchException("the unit would carry a password or config override variable; the server reads its password from service.json only (plan G2) and its config from the v2 home only (V3)");
        }

        StringBuilder b = new();
        b.Append("[Unit]\n");
        b.Append("Description=lean-worker opencode 2 server (generated by LeanWorker opencode2 unit from runtime.json)\n");
        b.Append('\n');
        b.Append("[Service]\n");
        b.Append("Type=exec\n");
        // One root for the check, the binary and the working directory (V3: check refuses unless --home is
        // runtime.json's home, so the server never starts from a home the check did not cover).
        string plainRoot = Value(root, "WorkingDirectory");
        string launcherPath = variables.Single(v => string.Equals(v.Name, LauncherVariable, StringComparison.Ordinal)).Value;
        b.Append("ExecStartPre=").Append(launcherPath).Append(" opencode2 check --home ").Append(plainRoot).Append('\n');
        // The tool-scratch folders the environment below points at (#479 follow-up): created before every start,
        // outside the v2 home, never removed here.
        b.Append("ExecStartPre=/bin/mkdir -p");
        foreach (string dir in ToolScratch.UnitDirectories(scratch))
        {
            b.Append(' ').Append(Value(dir, "a tool-scratch directory"));
        }

        b.Append('\n');
        b.Append("ExecStart=").Append(Value(Path.Combine(plainRoot, "bin", "opencode"), "ExecStart")).Append(" serve --service\n");
        b.Append("WorkingDirectory=").Append(plainRoot).Append('\n');
        foreach ((string name, string value) in variables)
        {
            // Only a git pin's value may be empty (core.fsmonitor=, git's false): `Environment=NAME=` sets it empty.
            string shown = value.Length is 0 && name.StartsWith(GitConfigValuePrefix, StringComparison.Ordinal) ? string.Empty : Value(value, name);
            b.Append("Environment=").Append(Value(name, "a variable name")).Append('=').Append(shown).Append('\n');
        }

        b.Append("UnsetEnvironment=").AppendJoin(' ', V2Home.ClearedVariables.Select(v => Value(v, "a variable name"))).Append('\n');

        b.Append("Restart=on-failure\n");
        b.Append("MemoryMax=").Append(MemoryMax).Append('\n');
        b.Append('\n');
        b.Append("[Install]\n");
        b.Append("WantedBy=default.target\n");
        return b.ToString();
    }

    /// <summary>
    /// The unit's <c>Environment=</c> variables in order: the five <see cref="V2Home.IsolatedVariables"/> (inside the
    /// home), the home environment's remaining switches sorted by name, <see cref="ConfigDirVariable"/>,
    /// <see cref="LauncherVariable"/>, <see cref="NugetVariable"/>, the tool-scratch pairs
    /// (<see cref="ToolScratch.UnitVariables"/> under <paramref name="toolScratchRoot"/>, the #479 follow-up),
    /// <see cref="ShellVariable"/> and the server's git pins (<see cref="AddGitPins"/>).
    /// </summary>
    private static List<(string Name, string Value)> Variables(V2Home home, string configDir, string launcher, string nugetPackages, string toolScratchRoot)
    {
        IReadOnlyDictionary<string, string> environment = home.Environment();
        List<(string Name, string Value)> variables = [];
        foreach (string name in V2Home.IsolatedVariables)
        {
            variables.Add((name, environment[name]));
        }

        foreach ((string name, string value) in environment.Where(kv => !V2Home.IsolatedVariables.Contains(kv.Key, StringComparer.Ordinal)).OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            variables.Add((name, value));
        }

        variables.Add((ConfigDirVariable, AbsolutePath(configDir, ConfigDirVariable)));
        variables.Add((LauncherVariable, AbsolutePath(launcher, LauncherVariable)));
        variables.Add((NugetVariable, AbsolutePath(nugetPackages, NugetVariable)));
        foreach ((string name, string value) in ToolScratch.UnitVariables(AbsolutePath(toolScratchRoot, ToolScratch.Variable)))
        {
            variables.Add((name, value));
        }

        // The shell 2.4.2 runs a tool shell's (wrapped) command with is pinned: the guard's quoting is POSIX, and the
        // guard refuses every shell call when the server's SHELL is not bash or sh (spec 8a).
        variables.Add((ShellVariable, ServerShell));
        AddGitPins(variables);
        return variables;
    }

    /// <summary>
    /// Whether every character of <paramref name="value"/> is one a unit line takes unquoted: <c>A-Z a-z 0-9 / . _ @ + -</c>.
    /// </summary>
    public static bool Plain(string value) =>
        value.Length > 0 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '.' or '_' or '@' or '+' or '-');

    /// <summary>
    /// Auto-review 5: pins the server's own git (<see cref="V2Home.ServerGitPins"/>) by environment pairs, which outrank
    /// a repository's config: the home environment's <c>GIT_CONFIG_COUNT=0</c> becomes the pins' count, and each pin is
    /// added as <c>GIT_CONFIG_KEY_n</c>/<c>GIT_CONFIG_VALUE_n</c>.
    /// </summary>
    private static void AddGitPins(List<(string Name, string Value)> variables)
    {
        int count = variables.FindIndex(v => v.Name is GitConfigCountVariable);
        if (count < 0)
        {
            throw new LaunchException("the v2 environment has no " + GitConfigCountVariable + "; the unit cannot pin the server's git");
        }

        variables[count] = (GitConfigCountVariable, V2Home.ServerGitPins.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
        for (int n = 0; n < V2Home.ServerGitPins.Count; n++)
        {
            string index = n.ToString(System.Globalization.CultureInfo.InvariantCulture);
            variables.Add(("GIT_CONFIG_KEY_" + index, V2Home.ServerGitPins[n].Key));
            variables.Add((GitConfigValuePrefix + index, V2Home.ServerGitPins[n].Value));
        }
    }

    private static string Value(string value, string what)
    {
        return Plain(value)
            ? value
            : throw new LaunchException($"{what} \"{ContextLine.Escape(value)}\" has a character a unit line cannot take unquoted (only A-Z, a-z, 0-9 and /._@+- are allowed: no %, $, space, quote, backslash or line break); choose a plainer path");
    }

    private static string AbsolutePath(string path, string what)
    {
        ArgumentNullException.ThrowIfNull(path);
        return Path.IsPathFullyQualified(path)
            ? Value(Path.TrimEndingDirectorySeparator(ConfigDir.Clean(path, what)), what)
            : throw new LaunchException($"{what} must be an absolute path, got \"{ContextLine.Escape(path)}\"");
    }
}
