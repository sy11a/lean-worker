using System.Runtime.Versioning;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The parts of V3 and S1 that read this process's environment: <c>opencode2 check</c> on the host
/// (<see cref="Opencode2Command.CheckForHost"/>) finds runtime.json through <c>LEAN_WORKER_CONFIG_DIR</c> and refuses a
/// <c>--home</c> that is not runtime.json's v2 home; <see cref="V2Home.Environment"/> and the unit never pass on a
/// config override, password or injection variable the caller has. runtime.json, the v2 home and every variable are
/// the test's own (temp folders; the passwd home is only read, never written). Process-global.
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class Opencode2HostEnvironmentTests : IDisposable
{
    private readonly Opencode2Rig _rig = new();

    public void Dispose() => _rig.Dispose();

    private void WriteRuntimeJson(string home)
    {
        string json = "{\"schema\":1,\"opencode2\":{\"url\":\"http://127.0.0.1:4296\",\"home\":\"" + home + "\",\"passwordFile\":\"" + _rig.PasswordFile + "\"}}";
        File.WriteAllText(Path.Combine(_rig.ConfigDirectory, RuntimeConfig.FileName), json);
    }

    private EnvScope ConfigScope() => new((ConfigDir.OverrideVariable, _rig.ConfigDirectory));

    [Fact]
    public async Task Check_on_the_host_refuses_a_home_that_is_not_runtime_jsonsAsync()
    {
        _ = await _rig.RunAsync();
        WriteRuntimeJson(_rig.Home);
        string other = Directory.CreateDirectory(Path.Combine(_rig.Base, "other")).FullName;
        using EnvScope scope = ConfigScope();

        LaunchException ex = Assert.Throws<LaunchException>(() => Opencode2Command.CheckForHost(other));

        Assert.Contains("--home " + other + " (real path " + other + ") is not runtime.json's v2 home " + _rig.Home, ex.Message, StringComparison.Ordinal);
        Assert.Contains("regenerate it with LeanWorker opencode2 unit", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Check_on_the_host_with_runtime_jsons_home_goes_on_to_the_shipped_listAsync()
    {
        _ = await _rig.RunAsync();
        WriteRuntimeJson(_rig.Home);
        string link = Path.Combine(_rig.Base, "home-link");
        _ = Directory.CreateSymbolicLink(link, _rig.Home);
        using EnvScope scope = ConfigScope();

        // The same real path, spelled directly or through a link, passes the home compare; the shipped list is empty, so
        // the check then refuses the installed version (no other refusal comes first).
        foreach (string home in (string[])[_rig.Home, link])
        {
            LaunchException ex = Assert.Throws<LaunchException>(() => Opencode2Command.CheckForHost(home));
            Assert.Contains("leads to version 2.4.2, which opencode-versions.json does not accept (V1)", ex.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task The_check_command_without_a_seam_exits_2_on_the_hostAsync()
    {
        _ = await _rig.RunAsync();
        WriteRuntimeJson(_rig.Home);
        using EnvScope scope = ConfigScope();
        await using StringWriter output = new();
        await using StringWriter error = new();

        int code = await Opencode2Command.RunAsync(["check", "--home", Path.Combine(_rig.Base, "other")], output, error);

        Assert.Equal(2, code);
        Assert.Contains("is not runtime.json's v2 home", error.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("relative/home")]
    [InlineData("./v2")]
    public void Check_on_the_host_refuses_a_relative_home(string home)
    {
        using EnvScope scope = ConfigScope();

        Assert.Contains("--home must be an absolute path", Assert.Throws<LaunchException>(() => Opencode2Command.CheckForHost(home)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Check_on_the_host_without_an_opencode2_block_is_refused()
    {
        File.WriteAllText(Path.Combine(_rig.ConfigDirectory, RuntimeConfig.FileName), "{\"schema\":1}");
        using EnvScope scope = ConfigScope();

        Assert.Contains("needs the opencode2 block", Assert.Throws<LaunchException>(() => Opencode2Command.CheckForHost(_rig.Home)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Check_on_the_host_ignores_HOME_and_XDG_CONFIG_HOME_pointing_elsewhere()
    {
        // The unit runs the check with HOME and XDG_* inside the v2 home: a runtime.json planted there is not read.
        WriteRuntimeJson(_rig.Home);
        string planted = Directory.CreateDirectory(Path.Combine(_rig.Base, "planted", "lean-worker")).FullName;
        File.WriteAllText(Path.Combine(planted, RuntimeConfig.FileName), "{\"schema\":1}");
        using EnvScope scope = new(
            (ConfigDir.OverrideVariable, _rig.ConfigDirectory), ("HOME", Path.Combine(_rig.Base, "planted")), ("XDG_CONFIG_HOME", Path.Combine(_rig.Base, "planted")));

        LaunchException ex = Assert.Throws<LaunchException>(() => Opencode2Command.CheckForHost(Path.Combine(_rig.Base, "elsewhere")));

        Assert.Contains("is not runtime.json's v2 home " + _rig.Home, ex.Message, StringComparison.Ordinal);
    }

    // ---- the environment a v2 process gets (V3, S1) ----

    /// <summary>
    /// The cleared variables this test process may set while other test classes run in parallel: not the git, loader
    /// and .NET ones, which would change the git and dotnet processes those tests start.
    /// </summary>
    private static (string Name, string? Value)[] Injected()
    {
        return
        [
            .. V2Home.ClearedVariables
                .Where(v => !v.StartsWith("GIT_", StringComparison.Ordinal) && !v.StartsWith("LD_", StringComparison.Ordinal)
                            && !v.StartsWith("DOTNET_", StringComparison.Ordinal) && v is not "SSH_ASKPASS")
                .Select(v => (v, (string?)"/tmp/injected")),
        ];
    }

    [Fact]
    public void The_v2_environment_carries_none_of_the_cleared_variables_the_caller_has()
    {
        using EnvScope scope = new(Injected());
        Assert.Contains(Injected(), v => v.Name is "OPENCODE_CONFIG");
        V2Home home = V2Home.Create(_rig.Home, _rig.V1Folders);

        IReadOnlyDictionary<string, string> env = home.Environment();

        Assert.DoesNotContain(env.Keys, k => V2Home.ClearedVariables.Contains(k, StringComparer.Ordinal));
        Assert.DoesNotContain(env.Keys, k => k.StartsWith("OPENCODE_CONFIG", StringComparison.Ordinal) || k.Contains("PASSWORD", StringComparison.Ordinal));
        Assert.DoesNotContain(env.Values, v => v.Contains("injected", StringComparison.Ordinal));
        foreach ((string name, string value) in V2Home.ProjectConfigSwitches.Concat(V2Home.CodeLoadSwitches))
        {
            Assert.Equal(value, env[name]);
        }

        Assert.Equal(_rig.Home + "/.gitconfig", env[V2Home.GitConfigGlobalVariable]);
    }

    [Fact]
    public void The_unit_carries_none_of_the_cleared_variables_the_caller_has()
    {
        using EnvScope scope = new(Injected());
        V2Home home = V2Home.Create(_rig.Home, _rig.V1Folders);

        string text = UnitText.Build(home, _rig.ConfigDirectory, Path.Combine(_rig.Base, "LeanWorker"), Path.Combine(_rig.RealHome, ".nuget", "packages"));

        Assert.DoesNotContain("injected", text, StringComparison.Ordinal);
        foreach (string name in V2Home.ClearedVariables)
        {
            Assert.DoesNotContain("Environment=" + name + "=", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void The_cleared_variables_are_the_reviewed_list()
    {
        Assert.Equal(
            [
                "OPENCODE_CONFIG", "OPENCODE_CONFIG_DIR", "OPENCODE_CONFIG_CONTENT", "OPENCODE_PERMISSION", "OPENCODE_SERVER_USERNAME",
                "OPENCODE_PASSWORD", "OPENCODE_SERVER_PASSWORD",
                "NODE_PATH", "NODE_OPTIONS", "BUN_OPTIONS", "BUN_INSTALL", "BUN_CONFIG_REGISTRY", "BUN_CONFIG_NO_VERIFY", "NPM_CONFIG_REGISTRY",
                "npm_config_registry", "BUN_INSTALL_CACHE_DIR", "BUN_INSTALL_GLOBAL_DIR", "BUN_CONFIG_TOKEN", "NPM_CONFIG_TOKEN",
                "GIT_CONFIG_PARAMETERS", "GIT_EXEC_PATH", "GIT_SSH_COMMAND", "GIT_SSH", "GIT_ASKPASS", "SSH_ASKPASS",
                "GIT_PROXY_COMMAND", "GIT_EXTERNAL_DIFF", "GIT_TEMPLATE_DIR", "GIT_DIR", "GIT_WORK_TREE", "GIT_OBJECT_DIRECTORY",
                "GIT_ALTERNATE_OBJECT_DIRECTORIES", "GIT_INDEX_FILE",
                "LD_PRELOAD", "LD_LIBRARY_PATH", "DOTNET_STARTUP_HOOKS", "DOTNET_ADDITIONAL_DEPS",
            ],
            V2Home.ClearedVariables,
            StringComparer.Ordinal);

        // Set instead of cleared: GIT_CONFIG_GLOBAL and GIT_CONFIG_COUNT (review 4 m4).
        Assert.DoesNotContain(V2Home.GitConfigGlobalVariable, V2Home.ClearedVariables, StringComparer.Ordinal);
        Assert.DoesNotContain("GIT_CONFIG_COUNT", V2Home.ClearedVariables, StringComparer.Ordinal);
    }
}
