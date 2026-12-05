// The Claude Code process a SessionStart hook runs under (spec T5, SessionStartHook): Claude Code runs a hook command
// through a shell, and the command may be the launcher run through `dotnet` or a wrapper script, so the hook's own pid
// and its parent are not the session's. The walk goes up the parent chain in /proc (ProcFs: the stat line's field 4 and
// command name, and the exe link) for at most MaxHops ancestors and takes (#274):
//   1. the first ancestor that is Claude Code itself (IsClaude: its command name is `claude`, or its exe is the Claude
//      Code binary), so a hook command wrapped in `timeout`, `nice`, `flock` or a Node shim records Claude, not the
//      wrapper that dies with the hook;
//   2. else the first ancestor whose command is not one of NotClaude (the P3-11 rule; a Claude Code run as `node` is found
//      this way when nothing wraps the hook).
// An ancestor counts only while its stat line is there and not exited and its parent can be read; the walk stops at the
// first that does not, at init, or after MaxHops. Neither found: none (the hook then writes no record).

namespace LeanWorker;

internal static class ClaudeAncestor
{
    /// <summary>
    /// The most ancestors the walk looks at.
    /// </summary>
    public const int MaxHops = 8;

    /// <summary>
    /// The command name of Claude Code (the native installer's <c>claude</c> link, and the title Claude Code sets).
    /// </summary>
    public const string ClaudeCommand = "claude";

    /// <summary>
    /// The commands the walk passes over: the shells a hook command runs under, <c>env</c>, <c>dotnet</c> (the launcher
    /// run through it) and the launcher itself (its app host, or a wrapper script of that name). A command name in /proc
    /// is cut at 15 bytes; every name here is shorter.
    /// </summary>
    public static readonly IReadOnlyList<string> NotClaude = ["sh", "bash", "zsh", "dash", "ksh", "mksh", "fish", "busybox", "env", "dotnet", "LeanWorker", "lean-worker"];

    /// <summary>
    /// The first ancestor of <paramref name="self"/> that is Claude Code (<see cref="IsClaude"/>), else the first whose
    /// command is not in <see cref="NotClaude"/>, with its stat line; null when there is neither within
    /// <see cref="MaxHops"/>.
    /// </summary>
    public static (int Pid, ProcStat Stat)? Of(ProcFs proc, int self)
    {
        ArgumentNullException.ThrowIfNull(proc);
        (int Pid, ProcStat Stat)? fallback = null;
        int pid = self;
        for (int hop = 0; hop < MaxHops; hop++)
        {
            if (proc.ParentOf(pid) is not { Ppid: > 1 } here || here.Ppid == pid)
            {
                break;
            }

            int parent = here.Ppid;
            ProcProbe up = proc.Stat(parent);
            if (up.Kind is not ProbeKind.Present || up.Stat.Exited || proc.ParentOf(parent) is not { } named)
            {
                break;
            }

            if (IsClaude(named.Command, proc.Exe(parent)))
            {
                return (parent, up.Stat);
            }

            if (fallback is null && !NotClaude.Contains(named.Command, StringComparer.Ordinal))
            {
                fallback = (parent, up.Stat);
            }

            pid = parent;
        }

        return fallback;
    }

    /// <summary>
    /// Whether a process is Claude Code: its command name is <see cref="ClaudeCommand"/>, or its exe (the target of
    /// <c>/proc/&lt;pid&gt;/exe</c>) is named <c>claude</c> or lies in the native installer's
    /// <c>.../claude/versions/&lt;version&gt;</c>.
    /// </summary>
    internal static bool IsClaude(string command, string? exe)
    {
        if (string.Equals(command, ClaudeCommand, StringComparison.Ordinal))
        {
            return true;
        }

        if (exe is not { Length: > 0 } || !Path.IsPathFullyQualified(exe))
        {
            return false;
        }

        if (string.Equals(Path.GetFileName(exe), ClaudeCommand, StringComparison.Ordinal))
        {
            return true;
        }

        string? versions = Path.GetDirectoryName(exe);
        return versions is not null && string.Equals(Path.GetFileName(versions), "versions", StringComparison.Ordinal)
               && string.Equals(Path.GetFileName(Path.GetDirectoryName(versions)), ClaudeCommand, StringComparison.Ordinal);
    }
}
