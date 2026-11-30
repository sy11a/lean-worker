// Operator ruling G2: v2 workers' tools get a git identity and nothing else from the operator. `opencode2 install`
// reads user.name and user.email from the operator's global git config (git from /usr/bin or /bin only, never PATH)
// with a cleared environment (only HOME, the operator's real home, and PATH=/usr/bin:/bin; no GIT_* passes through)
// and writes them, and only them, to <v2 home>/.gitconfig. No other key, no credential helper, no gh login, no NuGet
// credentials.

using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace LeanWorker;

internal static class GitIdentity
{
    /// <summary>
    /// The only PATH git runs with (its environment is otherwise cleared but for HOME).
    /// </summary>
    public const string SafePath = "/usr/bin:/bin";
    /// <summary>
    /// Where git is looked for, in order (never through PATH).
    /// </summary>
    public static readonly string[] GitPaths = ["/usr/bin/git", "/bin/git"];

    /// <summary>
    /// How long one <c>git config</c> call may take.
    /// </summary>
    public static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The value of <paramref name="key"/> in the operator's global git config (<c>git config --global --get</c>), one
    /// trailing line break removed; null when it is not set (git's exit 1). Throws <see cref="LaunchException"/> when
    /// git is not found, fails otherwise or does not finish in <see cref="CallTimeout"/>.
    /// </summary>
    public static async Task<string?> GlobalValueAsync(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        string git = GitPaths.FirstOrDefault(p => File.Exists(p))
            ?? throw new LaunchException($"git is not at {string.Join(" or ", GitPaths)}, so the git identity for the v2 home (plan G2) cannot be read");
        ProcessStartInfo start = new(git)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardErrorEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
        };
        foreach (string arg in (string[])["config", "--global", "--get", key])
        {
            start.ArgumentList.Add(arg);
        }

        // A cleared environment: no GIT_CONFIG_GLOBAL, GIT_CONFIG_PARAMETERS/COUNT, XDG_CONFIG_HOME or other GIT_* can
        // move where --global reads from; only the operator's real home and a fixed PATH pass.
        start.Environment.Clear();
        start.Environment["HOME"] = OperatorHome();
        start.Environment["PATH"] = SafePath;

        using CancellationTokenSource deadline = new(CallTimeout);
        try
        {
            using Process process = Process.Start(start) ?? throw new LaunchException($"{git} could not be started");
            process.StandardInput.Close();
            Task<string> output = process.StandardOutput.ReadToEndAsync(deadline.Token);
            Task<string> error = process.StandardError.ReadToEndAsync(deadline.Token);
            try
            {
                await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                throw new LaunchException($"{git} config --global --get {key} did not finish within {CallTimeout.TotalSeconds.ToString(CultureInfo.InvariantCulture)} s");
            }

            string value = await output.ConfigureAwait(false);
            string failure = await error.ConfigureAwait(false);
            return process.ExitCode switch
            {
                0 => value.EndsWith('\n') ? value[..^1] : value,
                1 => null,
                _ => throw new LaunchException($"{git} config --global --get {key} failed (exit {process.ExitCode.ToString(CultureInfo.InvariantCulture)}): {ContextLine.Escape(failure.Trim())}"),
            };
        }
        catch (Win32Exception ex)
        {
            throw new LaunchException($"{git} could not be started: {ContextLine.Escape(ex.Message)}");
        }
    }

    /// <summary>
    /// The operator's real home: the passwd entry's home (<c>getpwuid(geteuid())</c>), else an absolute
    /// <c>$HOME</c>; throws <see cref="LaunchException"/> when neither is known.
    /// </summary>
    private static string OperatorHome() =>
        OperatorHome(() => OperatingSystem.IsLinux() ? NativeMethods.PasswdHome() : null, name => Environment.GetEnvironmentVariable(name));

    /// <summary>
    /// <see cref="OperatorHome()"/> with its sources handed in: <paramref name="passwdHome"/> gives the passwd entry's
    /// home (null when unknown), <paramref name="env"/> an environment variable's value.
    /// </summary>
    internal static string OperatorHome(Func<string?> passwdHome, Func<string, string?> env)
    {
        ArgumentNullException.ThrowIfNull(passwdHome);
        ArgumentNullException.ThrowIfNull(env);
        if (passwdHome() is { } passwd && Path.IsPathFullyQualified(passwd))
        {
            return passwd;
        }

        return env("HOME") is { } home && Path.IsPathFullyQualified(home)
            ? home
            : throw new LaunchException("the home directory is not known (no passwd entry home and no absolute HOME), so the operator's git identity (plan G2) cannot be read");
    }

    /// <summary>
    /// The <c>.gitconfig</c> text holding only <c>[user] name</c> and <c>email</c>, each read through
    /// <paramref name="globalValue"/>. Refuses (<see cref="LaunchException"/>) a missing or empty value, or one holding a
    /// line break, <c>"</c>, <c>\</c> or a control character. The values are written quoted, so <c>#</c> and <c>;</c>
    /// stay part of them.
    /// </summary>
    public static async Task<string> ConfigTextAsync(Func<string, Task<string?>> globalValue)
    {
        ArgumentNullException.ThrowIfNull(globalValue);
        string name = Checked("user.name", await globalValue("user.name").ConfigureAwait(false));
        string email = Checked("user.email", await globalValue("user.email").ConfigureAwait(false));
        return $"[user]\n\tname = \"{name}\"\n\temail = \"{email}\"\n";
    }

    /// <summary>
    /// Whether <paramref name="text"/> is exactly what <see cref="ConfigTextAsync"/> writes: the <c>[user]</c> line, a
    /// quoted <c>name</c> and a quoted <c>email</c>, each a value it would take, and nothing else (V3: the v2 home's
    /// <c>.gitconfig</c> is checked at every launch, as git reads it in every tool shell).
    /// </summary>
    public static bool IsWrittenText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (!text.EndsWith('\n'))
        {
            return false;
        }

        string[] lines = text[..^1].Split('\n');
        return lines.Length is 3 && lines[0] is "[user]"
            && Quoted(lines[1], "\tname = ") is { } name && Allowed(name)
            && Quoted(lines[2], "\temail = ") is { } email && Allowed(email);
    }

    private static string? Quoted(string line, string prefix)
    {
        return line.Length >= prefix.Length + 2 && line.StartsWith(prefix, StringComparison.Ordinal) && line[prefix.Length] is '"' && line.EndsWith('"')
            ? line[(prefix.Length + 1)..^1]
            : null;
    }

    private static bool Allowed(string value) =>
        !string.IsNullOrWhiteSpace(value) && !value.Any(c => c is '\n' or '\r' or '"' or '\\' || char.IsControl(c) || ContextLine.Refused(c));

    private static string Checked(string key, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new LaunchException($"the operator's global git config has no {key}; set it (git config --global {key} ...) and install again: v2 workers get only this identity (plan G2)");
        }

        if (!Allowed(value))
        {
            throw new LaunchException($"the operator's global git {key} holds a line break, a quote, a backslash or a control character, which the v2 home's .gitconfig does not take (plan G2)");
        }

        return value;
    }
}
