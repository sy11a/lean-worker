using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// install.sh --scope project copies the launcher into a consumer repo's .claude/skills/lean-worker/launcher.
/// When the consumer repo uses central package management (its own Directory.Packages.props above the copied
/// project), the launcher must not inherit ManagePackageVersionsCentrally=true: it has no central version for
/// Microsoft.Data.Sqlite of its own and must use the explicit version in its csproj, so restore never fails
/// with NU1010. A checkout of this repository still resolves the version centrally.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class LauncherProjectCpmTests : IDisposable
{
    private readonly TempDirs _dirs = new();

    public void Dispose() => _dirs.Dispose();

    private static string RepoRoot()
    {
        DirectoryInfo? d = new(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "skills", "lean-worker", "launcher", "prices.json")))
        {
            d = d.Parent;
        }

        return d?.FullName ?? throw new InvalidOperationException("no repository root above " + AppContext.BaseDirectory);
    }

    private static async Task<string> CentralPropertyAsync(string project, string cwd)
    {
        ProcessStartInfo psi = new(LauncherProcess.DotnetHost())
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = cwd,
        };
        psi.ArgumentList.Add("msbuild");
        psi.ArgumentList.Add(project);
        psi.ArgumentList.Add("-nologo");
        psi.ArgumentList.Add("-getProperty:ManagePackageVersionsCentrally");
        psi.Environment["DOTNET_NOLOGO"] = "1";
        psi.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        using Process process = Process.Start(psi)!;
        Task<string> stdout = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        Task<string> stderr = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        string output = (await stdout).Trim();
        string error = (await stderr).Trim();
        Assert.True(process.ExitCode is 0, $"dotnet msbuild failed ({process.ExitCode.ToString(CultureInfo.InvariantCulture)}): {error}{output}");
        return output;
    }

    [Fact]
    public async Task An_installed_copy_in_a_cpm_consumer_repo_turns_central_management_offAsync()
    {
        string consumer = _dirs.Create("lw-cpm-consumer");
        await File.WriteAllTextAsync(Path.Combine(consumer, "Directory.Packages.props"), """
            <Project>
              <PropertyGroup>
                <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
              </PropertyGroup>
              <ItemGroup>
                <PackageVersion Include="Microsoft.Data.Sqlite" Version="8.0.11" />
              </ItemGroup>
            </Project>
            """, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(consumer, "Consumer.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup>
            </Project>
            """, TestContext.Current.CancellationToken);
        string launcher = Path.Combine(consumer, ".claude", "skills", "lean-worker", "launcher");
        _ = Directory.CreateDirectory(launcher);
        string copied = Path.Combine(launcher, "LeanWorker.csproj");
        File.Copy(Path.Combine(RepoRoot(), "skills", "lean-worker", "launcher", "LeanWorker.csproj"), copied);

        Assert.Equal("false", await CentralPropertyAsync(copied, consumer));
    }

    [Fact]
    public async Task A_checkout_keeps_central_version_managementAsync()
    {
        string project = Path.Combine(RepoRoot(), "skills", "lean-worker", "launcher", "LeanWorker.csproj");

        Assert.Equal("true", await CentralPropertyAsync(project, RepoRoot()));
    }
}
