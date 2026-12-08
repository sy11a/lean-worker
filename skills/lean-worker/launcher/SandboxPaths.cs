namespace LeanWorker;

/// <summary>
/// The paths a v2 worker session's floor and tool-shell sandbox are built from (<see cref="FloorV2"/>): the session's
/// directory (<paramref name="Worktree"/>, the run's worktree or workspace), the v2 home, the server's password file,
/// the run dir and the user's uid.
/// </summary>
internal sealed record SandboxPaths(string Worktree, string V2Home, string PasswordFile, string RunDir, uint Uid)
{
    /// <summary>
    /// The per-run sandbox folder: <c>&lt;runDir&gt;/sandbox</c>.
    /// </summary>
    public string Root => Path.Combine(Path.GetFullPath(RunDir), "sandbox");

    /// <summary>
    /// The tool shell's <c>HOME</c> (outside the v2 home): <c>&lt;runDir&gt;/sandbox/home</c>.
    /// </summary>
    public string Home => Path.Combine(Root, "home");

    /// <summary>
    /// The tool shell's <c>/tmp</c>: <c>&lt;runDir&gt;/sandbox/tmp</c>.
    /// </summary>
    public string Tmp => Path.Combine(Root, "tmp");

    /// <summary>
    /// #334: the seccomp filter the sandbox prefix's shell redirection opens for bwrap's <c>--seccomp</c>:
    /// <c>&lt;runDir&gt;/sandbox/seccomp.bpf</c>.
    /// </summary>
    public string Seccomp => Path.Combine(Root, "seccomp.bpf");

    /// <summary>
    /// #234: the private git dir copy a git-writing profile's worker git writes (<c>GIT_DIR</c>):
    /// <c>&lt;runDir&gt;/sandbox/git</c>. The launcher imports it into the real git dir after the run (GitImport).
    /// </summary>
    public string GitCopy => Path.Combine(Root, "git");

    /// <summary>
    /// #234: where the import stages the copy's objects while git and the content check verify them (nothing
    /// unverified reaches the real store; deleted after the import, rejected files included):
    /// <c>&lt;runDir&gt;/sandbox/git-import</c>.
    /// </summary>
    public string GitImportStage => Path.Combine(Root, "git-import");
}
