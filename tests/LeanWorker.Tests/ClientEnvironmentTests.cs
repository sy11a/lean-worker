using System.Collections;
using System.Runtime.Versioning;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// P3-04 (spec L1, S2; operator decision #232): the run client's environment
/// (<see cref="Opencode2Runtime.ClientEnvironment"/>). The client gets exactly one password variable,
/// <see cref="Opencode2Runtime.ClientPasswordVariable"/>, set to the verified connection's password; never
/// <c>OPENCODE_SERVER_PASSWORD</c>, never a password value of the launcher's own environment, no launcher variable but
/// PATH and LANG, and none of the other <see cref="V2Home.ClearedVariables"/>.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class ClientEnvironmentTests : IDisposable
{
    private const string ServerPassword = "pw-of-the-verified-connection";
    private const string LauncherServerPassword = "launcher-server-password";
    private const string LauncherPassword = "launcher-password";

    private readonly Opencode2Rig _rig = new();
    private readonly FakeV2Server _server = new();

    public void Dispose()
    {
        _server.Dispose();
        _rig.Dispose();
    }

    /// <summary>
    /// The launcher's environment: both password variables with values other than the server's, every cleared
    /// variable, a config content, a provider key, its own HOME, PATH and LANG.
    /// </summary>
    private static Hashtable Launcher()
    {
        Hashtable launcher = new()
        {
            ["ANTHROPIC_API_KEY"] = "k",
            ["HOME"] = "/home/me",
            ["PATH"] = "/usr/bin:/bin",
            ["LANG"] = "C.UTF-8",
        };
        foreach (string name in V2Home.ClearedVariables)
        {
            launcher[name] = "launcher-" + name;
        }

        launcher["OPENCODE_SERVER_PASSWORD"] = LauncherServerPassword;
        launcher["OPENCODE_PASSWORD"] = LauncherPassword;
        return launcher;
    }

    [Fact]
    public async Task The_run_client_gets_the_connection_password_as_OPENCODE_PASSWORD_and_nothing_else_of_the_launcherAsync()
    {
        V2Home home = await _rig.InstalledAsync();
        V2Connection connection = V2Connection.ForTest(new Uri(FakeV2Server.Url), ServerPassword, "lean-worker-opencode2.service", "2.4.2", _server);
        Hashtable launcher = Launcher();
        IReadOnlyDictionary<string, string> own = home.Environment();

        Dictionary<string, string?> env = Opencode2Runtime.ClientEnvironment(home, connection, launcher);

        // The one password variable, from the connection.
        Assert.Equal(ServerPassword, env[Opencode2Runtime.ClientPasswordVariable]);
        Assert.Equal("OPENCODE_PASSWORD", Opencode2Runtime.ClientPasswordVariable);
        Assert.True(!env.TryGetValue("OPENCODE_SERVER_PASSWORD", out string? server) || server is null, "OPENCODE_SERVER_PASSWORD reaches the run client");

        // No password value of the launcher, under any name.
        Assert.DoesNotContain(env.Values, v => v is LauncherServerPassword or LauncherPassword);

        // None of the cleared variables but the client's password.
        Assert.All(V2Home.ClearedVariables.Where(v => v != Opencode2Runtime.ClientPasswordVariable),
            name => Assert.True(!env.TryGetValue(name, out string? v) || v is null, name + " reaches the run client"));

        // Every launcher variable is removed, but PATH and LANG (the launcher's) and what the home or the password set.
        Assert.All(launcher.Keys.OfType<string>(), name =>
        {
            Assert.True(env.ContainsKey(name), name + " is not removed from the run client's environment");
            string? value = env[name];
            if (name is "PATH" or "LANG")
            {
                Assert.Equal((string)launcher[name]!, value);
            }
            else if (name == Opencode2Runtime.ClientPasswordVariable)
            {
                Assert.Equal(ServerPassword, value);
            }
            else if (own.TryGetValue(name, out string? homeValue))
            {
                Assert.Equal(homeValue, value);
            }
            else
            {
                Assert.True(value is null, name + " of the launcher reaches the run client");
            }
        });
        Assert.NotEqual("/home/me", env["HOME"], StringComparer.Ordinal);

        // What is set: the home's environment, PATH, LANG and the password; nothing else.
        Assert.All(own, e => Assert.Equal(e.Value, env[e.Key]));
        string[] set = [.. env.Where(e => e.Value is not null).Select(e => e.Key).Order(StringComparer.Ordinal)];
        string[] expected = [.. own.Keys.Concat(["PATH", "LANG", Opencode2Runtime.ClientPasswordVariable]).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
        Assert.Equal(expected, set);
    }
}
