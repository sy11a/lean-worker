using System.Runtime.Versioning;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The sandbox's NuGet provisioning (defect 1, #19-class): the host's working user NuGet config is copied into the
/// per-run sandbox home (<c>&lt;run dir&gt;/sandbox/home/.nuget/NuGet/NuGet.Config</c>) mode 0600, the passwd entry's
/// home first and <c>$HOME</c> second; a missing, linked or empty source writes nothing and a second provisioning
/// overwrites the copy. The v2 home is never touched.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class SandboxNuGetTests : IDisposable
{
    private readonly TempDirs _dirs = new();

    /// <summary>
    /// The run dir whose sandbox the provisioning fills.
    /// </summary>
    private readonly string _runDir;

    /// <summary>
    /// A v2 home the provisioning must never touch.
    /// </summary>
    private readonly string _v2Home;

    public SandboxNuGetTests()
    {
        _runDir = _dirs.Create("lw-run");
        _v2Home = Path.Combine(_dirs.Create("lw-v2"), "opencode2");
    }

    public void Dispose() => _dirs.Dispose();

    private string SandboxHome => Path.Combine(_runDir, "sandbox", "home");

    private string Destination => Path.Combine(SandboxHome, ".nuget", "NuGet", "NuGet.Config");

    private static void HostConfig(string home, string text)
    {
        string folder = Path.Combine(home, ".nuget", "NuGet");
        _ = Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "NuGet.Config"), text);
    }

    private void Provision(Func<string?> passwdHome, Func<string, string?> env) =>
        SandboxNuGet.Provision(new SandboxPaths("/tmp/lw-worktree", _v2Home, "/tmp/lw-password", _runDir, Uid: 0), passwdHome, env);

    [Fact]
    public void The_host_config_is_copied_into_the_sandbox_home_0600()
    {
        string host = _dirs.Create("lw-host");
        HostConfig(host, "<configuration><packageSources /></configuration>");

        Provision(() => host, _ => null);

        Assert.Equal("<configuration><packageSources /></configuration>", File.ReadAllText(Destination));
        Assert.Equal(V2HomeFiles.Mode600, File.GetUnixFileMode(Destination));
        Assert.Equal(V2HomeFiles.Mode700, File.GetUnixFileMode(Path.GetDirectoryName(Destination)!));
    }

    [Fact]
    public void The_passwd_home_is_preferred_over_HOME()
    {
        string passwd = _dirs.Create("lw-passwd");
        string home = _dirs.Create("lw-home");
        HostConfig(passwd, "passwd");
        HostConfig(home, "home");

        Provision(() => passwd, env: name => name is "HOME" ? home : null);

        Assert.Equal("passwd", File.ReadAllText(Destination));
    }

    [Fact]
    public void HOME_is_used_when_the_passwd_home_has_none()
    {
        string passwd = _dirs.Create("lw-passwd-empty");
        string home = _dirs.Create("lw-home");
        HostConfig(home, "home");

        Provision(() => passwd, env: name => name is "HOME" ? home : null);

        Assert.Equal("home", File.ReadAllText(Destination));
    }

    [Fact]
    public void Without_a_source_nothing_is_written()
    {
        Provision(() => null, env: _ => null);

        Assert.False(Directory.Exists(SandboxHome));
    }

    [Fact]
    public void An_empty_source_is_not_copied()
    {
        string host = _dirs.Create("lw-host-empty");
        HostConfig(host, string.Empty);

        Provision(() => host, env: _ => null);

        Assert.False(File.Exists(Destination));
    }

    [Fact]
    public void A_link_at_the_source_is_not_followed()
    {
        string host = _dirs.Create("lw-host-link");
        string target = Path.Combine(host, "elsewhere.config");
        File.WriteAllText(target, "secret");
        _ = Directory.CreateDirectory(Path.Combine(host, ".nuget", "NuGet"));
        _ = File.CreateSymbolicLink(Path.Combine(host, ".nuget", "NuGet", "NuGet.Config"), target);

        Provision(() => host, env: _ => null);

        Assert.False(File.Exists(Destination));
    }

    [Fact]
    public void A_second_provisioning_overwrites_the_copy()
    {
        string host = _dirs.Create("lw-host-twice");
        HostConfig(host, "first");
        Provision(() => host, env: _ => null);
        File.WriteAllText(Path.Combine(host, ".nuget", "NuGet", "NuGet.Config"), "second");

        Provision(() => host, env: _ => null);

        Assert.Equal("second", File.ReadAllText(Destination));
    }

    [Fact]
    public void The_v2_home_is_never_touched()
    {
        string host = _dirs.Create("lw-host-v2");
        HostConfig(host, "config");

        Provision(() => host, env: _ => null);

        Assert.False(Directory.Exists(_v2Home));
    }
}
