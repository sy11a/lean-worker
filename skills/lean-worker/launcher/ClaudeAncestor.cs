// The Claude Code process a SessionStart hook runs under (spec T5, SessionStartHook): Claude Code runs a hook command
// through a shell, and the command may be the launcher run through `dotnet` or a wrapper script, so the hook's own pid
// and its parent are not the session's. The walk goes up the parent chain in /proc (ProcFs: the stat line's field 4 and
// command name) and takes the first ancestor whose command is not one of NotClaude; none within MaxHops ancestors, a
// chain that reaches init, or /proc that cannot tell: none (the hook then writes no record).

namespace LeanWorker;

internal static class ClaudeAncestor
{
    /// <summary>
    /// The most ancestors the walk looks at.
    /// </summary>
    public const int MaxHops = 8;

    /// <summary>
    /// The commands the walk passes over: the shells a hook command runs under, <c>env</c>, <c>dotnet</c> (the launcher
    /// run through it) and the launcher itself (its app host, or a wrapper script of that name). A command name in /proc
    /// is cut at 15 bytes; every name here is shorter.
    /// </summary>
    public static readonly IReadOnlyList<string> NotClaude = ["sh", "bash", "zsh", "dash", "ksh", "mksh", "fish", "busybox", "env", "dotnet", "LeanWorker", "lean-worker"];

    /// <summary>
    /// The first ancestor of <paramref name="self"/> whose command is not in <see cref="NotClaude"/>, with its stat
    /// line; null when there is none within <see cref="MaxHops"/>.
    /// </summary>
    public static (int Pid, ProcStat Stat)? Of(ProcFs proc, int self)
    {
        ArgumentNullException.ThrowIfNull(proc);
        int pid = self;
        for (int hop = 0; hop < MaxHops; hop++)
        {
            if (proc.ParentOf(pid) is not { Ppid: > 1 } here || here.Ppid == pid)
            {
                return null;
            }

            int parent = here.Ppid;
            ProcProbe up = proc.Stat(parent);
            if (up.Kind is not ProbeKind.Present || up.Stat.Exited || proc.ParentOf(parent) is not { } named)
            {
                return null;
            }

            if (!NotClaude.Contains(named.Command, StringComparer.Ordinal))
            {
                return (parent, up.Stat);
            }

            pid = parent;
        }

        return null;
    }
}
