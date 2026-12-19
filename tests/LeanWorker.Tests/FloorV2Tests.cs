using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// P3-05 (spec P1, 8a; plan section 9): the explicit floor of a v2 worker session (<see cref="FloorV2.Build"/>) and the
/// tool-shell sandbox it pins (<see cref="FloorV2.SandboxPrefix"/>). The floor: a <c>*</c> deny first, then the allows
/// and the shell asks, then only denies (later rules win); no shell <c>allow</c> at all, every wrapped rule an ask the
/// guard alone raises (M1); every v1 shell deny with its v2 twin, raw and wrapped (a table over DenyFloorTests' cases);
/// every write action denied the v2 home, the plugin folders, <c>.git</c> and <c>.opencode</c>; the secrets denied to
/// every file action; the server-side <c>grep</c>/<c>glob</c>/<c>list</c> denied (M2) and a profile's Glob/Grep as
/// sandboxed shell asks with their command runners denied. The sandbox: each section 9 requirement mapped to its flag,
/// the git allow-list (never <c>HEAD</c> or <c>index</c>, N2), the <c>.git</c> mask when absent, the hiding after every
/// writable bind, the socket masks, and the overlap refusals (<c>RefuseOverlaps</c>, m3).
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class FloorV2Tests : IDisposable
{
    private readonly TempDirs _dirs = new();
    private readonly string _worktree;
    private readonly string _home;
    private readonly string _passwordFile;
    private readonly string _runDir;

    public FloorV2Tests()
    {
        _worktree = ResolvedPath.Of(_dirs.Create("lw-fv2-wt"));
        MakeGitDir(Path.Combine(_worktree, ".git"), "main");
        _home = ResolvedPath.Of(_dirs.Create("lw-fv2-home"));
        File.WriteAllText(Path.Combine(_home, ".gitconfig"), "[user]\n\tname = T\n");
        _ = Directory.CreateDirectory(Path.Combine(_home, "plugins", V2WorkerChecks.GuardName));
        string state = ResolvedPath.Of(_dirs.Create("lw-fv2-state"));
        _passwordFile = Path.Combine(state, "opencode2", "server.password");
        _ = Directory.CreateDirectory(Path.GetDirectoryName(_passwordFile)!);
        File.WriteAllText(_passwordFile, "pw\n");
        _runDir = ResolvedPath.Of(_dirs.Create("lw-fv2-run"));
    }

    public void Dispose() => _dirs.Dispose();

    /// <summary>
    /// A git dir as <c>git init</c> leaves it, plus the per-worktree and shared entries the allow-list names.
    /// </summary>
    private static void MakeGitDir(string gitDir, string branch)
    {
        foreach (string folder in (string[])["objects", "logs", "hooks", "info", "refs/heads", "refs/tags"])
        {
            _ = Directory.CreateDirectory(Path.Combine(gitDir, folder));
        }

        File.WriteAllText(Path.Combine(gitDir, "HEAD"), "ref: refs/heads/" + branch + "\n");
        File.WriteAllText(Path.Combine(gitDir, "refs", "heads", branch), new string('a', 40) + "\n");
        foreach (string file in (string[])["index", "config", "ORIG_HEAD", "COMMIT_EDITMSG", "packed-refs"])
        {
            File.WriteAllText(Path.Combine(gitDir, file), "x\n");
        }
    }

    private SandboxPaths Paths(string? worktree = null, string? home = null, string? runDir = null, uint? uid = null) =>
        new(worktree ?? _worktree, home ?? _home, _passwordFile, runDir ?? _runDir, uid ?? NativeMethods.EffectiveUid());

    private RunSpec Spec(List<string> tools, List<string>? allowed = null, List<string>? denied = null, string mode = "acceptEdits")
    {
        return new(
            RunDir: _runDir, Provider: "anthropic", Model: "claude-haiku-4-5", Effort: "medium", Variant: null, Tools: tools,
            Allowed: allowed ?? [], Denied: denied ?? [.. Launcher.DeniedFloor], Budget: 2m, WrapUp: false, PermissionMode: mode,
            McpConfig: null, SystemFile: null, ReplaceSystemPrompt: false, Mode: "bare", CacheTtl: "5m", KeepClaudeMd: true,
            KeepMemory: true, KeepHooks: false, KeepUserEnv: false, ClaudeSettings: null, ProviderInfo: new Provider("anthropic", o: null),
            WorkspaceRoot: Directory.CreateTempSubdirectory("lw-workspace").FullName);
    }

    private static List<(string Action, string Resource, string Effect)> Rules(JsonArray floor) =>
        [.. floor.Select(r => (r!["action"]!.GetValue<string>(), r["resource"]!.GetValue<string>(), r["effect"]!.GetValue<string>()))];

    private static string[] Tokens(string prefix) => prefix.Split(' ');

    /// <summary>
    /// Whether <paramref name="tokens"/> holds <paramref name="sequence"/> as consecutive tokens; its first index or -1.
    /// </summary>
    private static int IndexOf(string[] tokens, params string[] sequence)
    {
        for (int i = 0; i + sequence.Length <= tokens.Length; i++)
        {
            if (tokens.AsSpan(i, sequence.Length).SequenceEqual(sequence))
            {
                return i;
            }
        }

        return -1;
    }

    private static int LastWritableBind(string[] tokens) => Array.LastIndexOf(tokens, "--bind");

    private static string[] WritableSources(string[] tokens) =>
        [.. Enumerable.Range(0, tokens.Length - 1).Where(i => tokens[i] is "--bind").Select(i => tokens[i + 1])];

    private static string Tail(SandboxPaths paths) =>
        " -- /usr/bin/setpriv --pdeathsig KILL /bin/bash -c '" + FloorV2.ShellScript + "' lean-worker-shell 35< " + paths.Seccomp;

    // ---- the floor's order ----

    [Fact]
    public void The_floor_is_a_star_deny_then_the_allows_and_asks_then_only_denies()
    {
        RunSpec spec = Spec(["Read", "Edit", "Write", "Bash", "Glob", "Grep", "WebFetch"], ["Bash(ls:*)", "Bash(git status:*)"], [.. Launcher.DeniedFloor, "Bash(rm:*)"]);

        List<(string Action, string Resource, string Effect)> rules = Rules(FloorV2.Build(spec, Paths()));

        Assert.Equal(("*", "*", "deny"), rules[0]);
        int lastGrant = rules.FindLastIndex(r => r.Effect is not "deny");
        int firstDeny = rules.FindIndex(1, r => r.Effect is "deny");
        Assert.True(lastGrant < firstDeny, "a grant comes after a deny at " + firstDeny.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal((FloorV2.ExternalDirectory, "*", "deny"), rules[firstDeny]);
        string[] allows = [.. rules.Where(r => r.Effect is "allow").Select(r => r.Action + " " + r.Resource)];
        Assert.Equal(["read *", "edit *", "apply_patch *", "write *", "webfetch *"], allows, StringComparer.Ordinal);
        Assert.All(rules.Where(r => r.Effect is not "deny"), r => Assert.Contains(r.Effect, (string[])["allow", "ask"], StringComparer.Ordinal));
    }

    [Fact]
    public void A_deny_of_an_allowed_pattern_comes_later_so_it_wins()
    {
        RunSpec spec = Spec(["Bash"], ["Bash(git push:*)", "Bash(git:*)"], [.. Launcher.DeniedFloor, "Bash(git push:*)"]);
        string prefix = FloorV2.SandboxPrefix(spec, Paths());

        List<(string Action, string Resource, string Effect)> rules = Rules(FloorV2.Build(spec, Paths()));

        int ask = rules.IndexOf((FloorV2.ShellAction, FloorV2.Wrapped(prefix, "git push *"), "ask"));
        int broader = rules.IndexOf((FloorV2.ShellAction, FloorV2.Wrapped(prefix, "git *"), "ask"));
        int deny = rules.IndexOf((FloorV2.ShellAction, FloorV2.Wrapped(prefix, "git push*"), "deny"));
        Assert.True(ask > 0 && broader > 0 && deny > ask && deny > broader, string.Create(System.Globalization.CultureInfo.InvariantCulture, $"ask {ask}, broader {broader}, deny {deny}"));
        Assert.Contains((FloorV2.ShellAction, "git push*", "deny"), rules);
    }

    // ---- no shell allow (M1) ----

    public static TheoryData<string, string> ShellProfiles()
    {
        return new()
        {
            { "acceptEdits", "Bash(ls:*)|Bash(git status:*)|Bash(echo*)" },
            { "bypassPermissions", "Bash(ls:*)" },
            { "default", "Bash(*)" },
            { "acceptEdits", string.Empty },
        };
    }

    [Theory]
    [MemberData(nameof(ShellProfiles))]
    public void No_shell_rule_is_an_allow_and_every_wrapped_grant_is_an_ask(string mode, string allowed)
    {
        RunSpec spec = Spec(["Read", "Bash", "Glob", "Grep"], [.. allowed.Split('|', StringSplitOptions.RemoveEmptyEntries)], mode: mode);
        string prefix = FloorV2.SandboxPrefix(spec, Paths());

        List<(string Action, string Resource, string Effect)> rules = Rules(FloorV2.Build(spec, Paths()));

        Assert.DoesNotContain(rules, r => r.Action is FloorV2.ShellAction && r.Effect is "allow");
        Assert.DoesNotContain(rules, r => r.Action is "*" && r.Effect is not "deny");
        Assert.All(rules.Where(r => r.Action is FloorV2.ShellAction && r.Effect is not "deny"), r =>
        {
            Assert.Equal(FloorV2.ShellEffect, r.Effect);
            Assert.StartsWith(prefix + " '", r.Resource, StringComparison.Ordinal);
        });
        Assert.Equal("ask", FloorV2.ShellEffect);
        // v1's split: an explicit Bash(*) grant is the wrapped '*' ask in every mode; bypass reaches '*' without one.
        bool everything = mode is "bypassPermissions" || allowed.Split('|').Contains("Bash(*)", StringComparer.Ordinal);
        Assert.Equal(everything, rules.Contains((FloorV2.ShellAction, FloorV2.Wrapped(prefix, "*"), "ask")));
    }

    [Fact]
    public void A_profile_without_a_shell_tool_has_no_shell_grant_and_its_denies_stay_raw()
    {
        List<(string Action, string Resource, string Effect)> rules = Rules(FloorV2.Build(Spec(["Read", "Edit"]), Paths()));

        Assert.DoesNotContain(rules, r => r.Action is FloorV2.ShellAction && r.Effect is not "deny");
        Assert.All(rules.Where(r => r.Action is FloorV2.ShellAction), r => Assert.DoesNotContain(FloorV2.BwrapPath, r.Resource, StringComparison.Ordinal));
        Assert.All(Launcher.DeniedFloor, d => Assert.Contains((FloorV2.ShellAction, d[5..^1].Replace(":*", "*", StringComparison.Ordinal), "deny"), rules));
    }

    [Fact]
    public void A_tool_with_no_opencode_equivalent_is_refused() =>
        Assert.Contains("has no opencode equivalent", Assert.Throws<LaunchException>(() => FloorV2.Build(Spec(["Read", "Task"]), Paths())).Message, StringComparison.Ordinal);

    // ---- every v1 deny has a v2 twin ----

    /// <summary>
    /// The denied lists of DenyFloorTests' cases.
    /// </summary>
    public static TheoryData<string> DeniedLists()
    {
        return
        [
            string.Join('|', Launcher.DeniedFloor),
            string.Join('|', Launcher.DeniedFloor.Append("Bash(git push:*)")),
            string.Join('|', Launcher.DeniedFloor.Append("Bash(rm:*)")),
            string.Join('|', Launcher.DeniedFloor.Append("Bash(curl:*)")),
        ];
    }

    [Theory]
    [MemberData(nameof(DeniedLists))]
    public void Every_v1_shell_deny_has_a_v2_twin_raw_and_wrapped(string deniedList)
    {
        List<string> denied = [.. deniedList.Split('|')];
        RunSpec spec = Spec(["Read", "Bash"], ["Bash(ls:*)", "Bash(git:*)"], denied);
        string[] v1;
        using (new FakeOnPath("opencode"))
        {
            Prepared p = new OpencodeRuntime().Prepare(spec);
            try
            {
                JsonObject bash = JsonNode.Parse(p.Env["OPENCODE_CONFIG_CONTENT"]!)!["permission"]!["bash"]!.AsObject();
                // Every v1 deny but the "*" catch-all, v1's project plugin deny (m8) included: since #236 the v2 floor
                // keeps it too, raw and wrapped (besides masking .opencode in the sandbox and denying its edits).
                v1 = [.. bash.Where(kv => kv.Key is not "*" && kv.Value!.GetValue<string>() is "deny").Select(kv => kv.Key)];
            }
            finally
            {
                Directory.Delete(p.ScratchDirectory!, recursive: true);
            }
        }

        string prefix = FloorV2.SandboxPrefix(spec, Paths());
        List<(string Action, string Resource, string Effect)> rules = Rules(FloorV2.Build(spec, Paths()));

        Assert.Equal(denied.Count + 1, v1.Length);
        Assert.Contains(OpencodeRuntime.ProjectPluginDeny, v1, StringComparer.Ordinal);
        Assert.All(v1, key =>
        {
            Assert.Contains((FloorV2.ShellAction, key, "deny"), rules);
            Assert.Contains((FloorV2.ShellAction, FloorV2.Wrapped(prefix, key), "deny"), rules);
        });
    }

    // ---- #236: the project plugin deny, raw and wrapped ----

    [Fact]
    public void The_project_plugin_deny_is_v1s_own_pattern()
    {
        Assert.Equal("*.opencode/plugin*", FloorV2.ProjectPluginDeny);
        Assert.Equal(OpencodeRuntime.ProjectPluginDeny, FloorV2.ProjectPluginDeny);
    }

    /// <summary>
    /// #236: every floor with a shell denies <c>*.opencode/plugin*</c> raw and wrapped after its last ask, whatever the
    /// profile's own denied list (an empty one included); a floor without a shell keeps it raw.
    /// </summary>
    [Theory]
    [InlineData("acceptEdits", "Bash(ls:*)|Bash(mkdir:*)", true)]
    [InlineData("bypassPermissions", "", true)]
    [InlineData("default", "Bash(*)", true)]
    [InlineData("acceptEdits", "Bash(ls:*)", false)]
    public void The_project_plugin_deny_is_in_every_shell_floor_raw_and_wrapped_after_every_ask(string mode, string allowed, bool emptyDenied)
    {
        List<string>? denied = emptyDenied ? [] : null;
        RunSpec spec = Spec(["Read", "Bash", "Glob"], [.. allowed.Split('|', StringSplitOptions.RemoveEmptyEntries)], denied, mode);
        string prefix = FloorV2.SandboxPrefix(spec, Paths());

        List<(string Action, string Resource, string Effect)> rules = Rules(FloorV2.Build(spec, Paths()));

        int lastGrant = rules.FindLastIndex(r => r.Effect is not "deny");
        Assert.True(rules.IndexOf((FloorV2.ShellAction, "*.opencode/plugin*", "deny")) > lastGrant);
        Assert.True(rules.IndexOf((FloorV2.ShellAction, FloorV2.Wrapped(prefix, "*.opencode/plugin*"), "deny")) > lastGrant);
        Assert.DoesNotContain(rules, r => r.Resource.Contains(".opencode/plugin", StringComparison.Ordinal) && r.Action is FloorV2.ShellAction && r.Effect is not "deny");
    }

    [Fact]
    public void A_floor_without_a_shell_keeps_the_project_plugin_deny_raw()
    {
        List<(string Action, string Resource, string Effect)> rules = Rules(FloorV2.Build(Spec(["Read", "Edit"], denied: []), Paths()));

        Assert.Equal([(FloorV2.ShellAction, "*.opencode/plugin*", "deny")], rules.Where(r => r.Action is FloorV2.ShellAction && r.Resource.Contains(".opencode/plugin", StringComparison.Ordinal)));
    }

    // ---- file denies ----

    public static TheoryData<string> EditActions() => [.. FloorV2.EditActions];

    [Theory]
    [MemberData(nameof(EditActions))]
    public void Every_write_action_is_denied_the_v2_home_the_plugin_folders_dot_git_and_dot_opencode(string action)
    {
        List<(string Action, string Resource, string Effect)> rules = Rules(FloorV2.Build(Spec(["Read", "Edit", "Write", "Bash"]), Paths()));

        string[] resources =
        [
            ".git", ".git/**", "**/.git", "**/.git/**", ".opencode", ".opencode/**", "**/.opencode", "**/.opencode/**", "**/.opencode/plugin*/**",
            _worktree + "/.git", _worktree + "/.git/**", _worktree + "/.opencode", _worktree + "/.opencode/**", _home, _home + "/**",
        ];
        Assert.All(resources, r => Assert.Contains((action, r, "deny"), rules));
        int lastGrant = rules.FindLastIndex(r => r.Effect is not "deny");
        Assert.True(rules.IndexOf((action, _home + "/**", "deny")) > lastGrant);
    }

    /// <summary>
    /// #239: the worktree base of 2.4.2's worktree tools is denied by name, with and without <c>/**</c>, for every form
    /// of the v2 home (as written and resolved), after the last grant. The v2 home's own <c>/**</c> deny covers the same
    /// paths, so only this test turns red when these two resources go.
    /// </summary>
    [Theory]
    [MemberData(nameof(EditActions))]
    public void Every_write_action_is_denied_the_worktree_base_under_every_form_of_the_v2_home(string action)
    {
        string link = Path.Combine(_dirs.Create("lw-fv2-wtlink"), "home");
        _ = Directory.CreateSymbolicLink(link, _home);

        List<(string Action, string Resource, string Effect)> rules = Rules(FloorV2.Build(Spec(["Read", "Edit", "Write", "Bash"]), Paths(home: link)));

        int lastGrant = rules.FindLastIndex(r => r.Effect is not "deny");
        Assert.All(new[] { link, _home }, home =>
        {
            string baseFolder = home + "/.local/share/opencode/worktree";
            Assert.True(rules.IndexOf((action, baseFolder, "deny")) > lastGrant, baseFolder);
            Assert.True(rules.IndexOf((action, baseFolder + "/**", "deny")) > lastGrant, baseFolder + "/**");
        });
    }

    [Fact]
    public void The_write_actions_are_every_candidate_name_and_the_read_actions_include_the_walking_ones()
    {
        Assert.Equal(["edit", "write", "patch", "apply_patch", "multiedit"], FloorV2.EditActions, StringComparer.Ordinal);
        Assert.Equal(["read", "list", "glob", "grep"], FloorV2.ReadActions, StringComparer.Ordinal);
        Assert.Equal(["list", "glob", "grep"], FloorV2.WalkingActions, StringComparer.Ordinal);
    }

    [Fact]
    public void Both_service_json_files_and_the_password_file_are_denied_to_every_file_action()
    {
        List<(string Action, string Resource, string Effect)> rules = Rules(FloorV2.Build(Spec(["Read", "Edit"]), Paths()));

        string[] secrets = [Path.Combine(_home, ".config", "opencode", "service.json"), Path.Combine(_home, ".local", "state", "opencode", "service.json"), _passwordFile];
        foreach (string action in FloorV2.ReadActions.Concat(FloorV2.EditActions))
        {
            Assert.All(secrets, s => Assert.Contains((action, s, "deny"), rules));
        }
    }

    [Fact]
    public void A_linked_v2_home_is_denied_as_written_and_as_its_real_path()
    {
        string link = Path.Combine(_dirs.Create("lw-fv2-link"), "home");
        _ = Directory.CreateSymbolicLink(link, _home);

        List<(string Action, string Resource, string Effect)> rules = Rules(FloorV2.Build(Spec(["Edit"]), Paths(home: link)));

        Assert.Contains(("edit", link + "/**", "deny"), rules);
        Assert.Contains(("edit", _home + "/**", "deny"), rules);
        Assert.Contains(("read", Path.Combine(_home, ".config", "opencode", "service.json"), "deny"), rules);
    }

    // ---- the server-side walking tools (M2) and the search patterns ----

    [Fact]
    public void Grep_glob_and_list_are_denied_and_never_allowed_whatever_the_profile()
    {
        List<(string Action, string Resource, string Effect)> rules = Rules(FloorV2.Build(Spec(["Read", "Glob", "Grep", "Bash"]), Paths()));

        Assert.All(FloorV2.WalkingActions, a =>
        {
            Assert.Contains((a, "*", "deny"), rules);
            Assert.DoesNotContain(rules, r => r.Action == a && r.Effect is not "deny");
        });
        Assert.Equal(["read"], rules.Where(r => r.Effect is "allow").Select(r => r.Action), StringComparer.Ordinal);
    }

    // ---- #239: the worktree tools (a redundant belt) ----
    //
    // These check that FloorV2.WorktreeActions is emitted as the floor says, not that it protects anything. HX-239
    // (tests/LeanWorker.Harness/MEASURED.md) measured that 2.4.2's opencode_worktree_remove asks `edit` on the
    // worktree's path, which none of these actions match: the denies are inert. The floor refuses the removal of a
    // worktree under the v2 home by its file denies (the worktree base test above); for one inside the session's
    // location it cannot without refusing file edits, and the guard's execute.before refusal of a tool it does not know
    // is the only refusal (the guard runner's #239 case, GuardMeasureCases.HX_239_worktree_remove_guardedAsync).

    /// <summary>
    /// The redundant belt (#239): the worktree actions name the tool and are distinct, and none is the star.
    /// </summary>
    [Fact]
    public void The_redundant_worktree_belt_names_the_tool_offered_under_the_star_deny()
    {
        Assert.Contains("opencode_worktree_remove", FloorV2.WorktreeActions, StringComparer.Ordinal);
        Assert.Equal(FloorV2.WorktreeActions.Length, FloorV2.WorktreeActions.Distinct(StringComparer.Ordinal).Count());
        Assert.DoesNotContain("*", FloorV2.WorktreeActions, StringComparer.Ordinal);
    }

    /// <summary>
    /// Every profile shape (ShellProfiles' modes and grants, every mapped tool, no shell): every worktree action is
    /// denied for every resource after the last allow or ask, and no rule of that action is anything but a deny. A
    /// check of the redundant belt's shape only: 2.4.2's removal asks <c>edit</c>, which these denies do not match.
    /// </summary>
    public static TheoryData<string, string, string> WorktreeProfiles()
    {
        return new()
        {
            { "Read|Edit|Write|Bash|Glob|Grep|WebFetch", "acceptEdits", "Bash(ls:*)|Bash(git status:*)|Bash(echo*)" },
            { "Read|Edit|Write|Bash|Glob|Grep", "bypassPermissions", string.Empty },
            { "Read|Bash", "default", "Bash(*)" },
            { "Read|Edit", "acceptEdits", string.Empty },
            { "Read", "default", string.Empty },
        };
    }

    [Theory]
    [MemberData(nameof(WorktreeProfiles))]
    public void The_redundant_worktree_belt_denies_every_worktree_action_after_the_last_grant_in_every_profile(string tools, string mode, string allowed)
    {
        RunSpec spec = Spec([.. tools.Split('|')], [.. allowed.Split('|', StringSplitOptions.RemoveEmptyEntries)], mode: mode);

        List<(string Action, string Resource, string Effect)> rules = Rules(FloorV2.Build(spec, Paths()));

        int lastGrant = rules.FindLastIndex(r => r.Effect is not "deny");
        Assert.True(rules.IndexOf(("opencode_worktree_remove", "*", "deny")) > lastGrant, "opencode_worktree_remove");
        Assert.All(FloorV2.WorktreeActions, a =>
        {
            Assert.True(rules.IndexOf((a, "*", "deny")) > lastGrant, a);
            Assert.DoesNotContain(rules, r => r.Action == a && r.Effect is not "deny");
        });
        Assert.DoesNotContain(rules, r => r.Action.Contains("worktree", StringComparison.Ordinal) && r.Effect is not "deny");
    }

    [Theory]
    [InlineData("Glob", "find|find *|rg --no-config --files|rg --no-config --files *")]
    [InlineData("Grep", "rg --no-config|rg --no-config *|grep|grep *")]
    public void A_search_tool_is_sandboxed_shell_asks_with_rg_only_under_no_config(string tool, string patterns)
    {
        RunSpec spec = Spec(["Read", tool]);
        string prefix = FloorV2.SandboxPrefix(spec, Paths());

        List<(string Action, string Resource, string Effect)> rules = Rules(FloorV2.Build(spec, Paths()));

        string[] asks = [.. rules.Where(r => r.Action is FloorV2.ShellAction && r.Effect is "ask").Select(r => r.Resource)];
        Assert.Equal(patterns.Split('|').Select(p => FloorV2.Wrapped(prefix, p)), asks, StringComparer.Ordinal);
        Assert.DoesNotContain(FloorV2.Wrapped(prefix, "rg"), asks, StringComparer.Ordinal);
        Assert.DoesNotContain(FloorV2.Wrapped(prefix, "rg *"), asks, StringComparer.Ordinal);
    }

    [Theory]
    [InlineData("Glob")]
    [InlineData("Grep")]
    public void The_search_command_runners_are_denied_raw_and_wrapped_after_every_ask(string tool)
    {
        RunSpec spec = Spec(["Read", tool]);
        string prefix = FloorV2.SandboxPrefix(spec, Paths());

        List<(string Action, string Resource, string Effect)> rules = Rules(FloorV2.Build(spec, Paths()));

        string[] denies =
        [
            "find *-exec*", "find *-ok*", "find *-delete*", "find *-fprint*", "find *-fls*",
            "rg *--pre*", "rg *--hostname-bin*", "rg *--search-zip*", "RIPGREP_CONFIG_PATH=*", "* RIPGREP_CONFIG_PATH=*",
        ];
        int lastAsk = rules.FindLastIndex(r => r.Effect is "ask");
        Assert.All(denies, d =>
        {
            Assert.True(rules.IndexOf((FloorV2.ShellAction, d, "deny")) > lastAsk, d);
            Assert.True(rules.IndexOf((FloorV2.ShellAction, FloorV2.Wrapped(prefix, d), "deny")) > lastAsk, d);
        });
    }

    [Fact]
    public void Without_a_search_tool_no_search_deny_is_added()
    {
        List<(string Action, string Resource, string Effect)> rules = Rules(FloorV2.Build(Spec(["Read", "Bash"], ["Bash(ls:*)"]), Paths()));

        Assert.DoesNotContain(rules, r => r.Resource.Contains("RIPGREP_CONFIG_PATH", StringComparison.Ordinal));
        Assert.DoesNotContain(rules, r => r.Resource.Contains("-exec", StringComparison.Ordinal));
    }

    // ---- quoting ----

    [Theory]
    [InlineData("ls", "'ls'")]
    [InlineData("a'b", "'a'\\''b'")]
    [InlineData("''", "''\\'''\\'''")]
    [InlineData("", "''")]
    public void Quote_writes_one_single_quoted_word(string text, string quoted)
    {
        Assert.Equal(quoted, FloorV2.Quote(text));
        Assert.Equal("P " + quoted, FloorV2.Wrapped("P", text));
    }

    // ---- the sandbox prefix: its fixed head and tail ----

    [Fact]
    public void The_prefix_starts_from_a_cleared_environment_and_ends_with_bash_c_and_the_seccomp_redirection()
    {
        SandboxPaths paths = Paths();
        string[] t = Tokens(FloorV2.SandboxPrefix(Spec(["Bash"]), paths));
        string[] script = Tokens("'" + FloorV2.ShellScript + "'");

        Assert.Equal(
            [
                "/usr/bin/env", "-i", "PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin", "SHELL=/bin/bash",
                "GIT_CONFIG_NOSYSTEM=1", "GIT_CONFIG_COUNT=7",
                "GIT_CONFIG_KEY_0=submodule.recurse", "GIT_CONFIG_VALUE_0=false",
                "GIT_CONFIG_KEY_1=diff.ignoreSubmodules", "GIT_CONFIG_VALUE_1=all",
                "GIT_CONFIG_KEY_2=status.submoduleSummary", "GIT_CONFIG_VALUE_2=false",
                "GIT_CONFIG_KEY_3=core.fsmonitor", "GIT_CONFIG_VALUE_3=",
                "GIT_CONFIG_KEY_4=core.hooksPath", "GIT_CONFIG_VALUE_4=/dev/null",
                "GIT_CONFIG_KEY_5=protocol.file.allow", "GIT_CONFIG_VALUE_5=never",
                "GIT_CONFIG_KEY_6=core.untrackedCache", "GIT_CONFIG_VALUE_6=false",
                "GIT_CONFIG_GLOBAL=" + _home + "/.gitconfig",
                FloorV2.BwrapPath, "--new-session", "--unshare-pid", "--as-pid-1", "--unshare-ipc", "--seccomp", "35",
                "--ro-bind", "/", "/", "--dev", "/dev", "--proc", "/proc", "--ro-bind", "/sys", "/sys",
            ],
            t.Take(38), StringComparer.Ordinal);
        Assert.Equal(["--", "/usr/bin/setpriv", "--pdeathsig", "KILL", "/bin/bash", "-c", .. script, "lean-worker-shell", "35<", paths.Seccomp], t[^(script.Length + 9)..], StringComparer.Ordinal);
        Assert.Equal("/usr/bin/bwrap", FloorV2.BwrapPath);
        Assert.Equal(FloorV2.InnerShell, t[^(script.Length + 5)]);
    }

    /// <summary>
    /// #343: bwrap's <c>--die-with-parent</c> armed SIGKILL on the outer bwrap against the short-lived opencode-pty
    /// thread that spawned it (exit 137 under load); the prefix holds it nowhere, and pid 1's parent-death signal is
    /// <c>setpriv --pdeathsig KILL</c> right after <c>--</c>, then exactly the outer script.
    /// </summary>
    [Fact]
    public void The_prefix_holds_no_die_with_parent_and_runs_pid_1_through_setpriv()
    {
        string prefix = FloorV2.SandboxPrefix(Spec(["Bash"], ["Bash(git commit:*)"]), Paths());
        string[] t = Tokens(prefix);

        Assert.DoesNotContain("--die-with-parent", prefix, StringComparison.Ordinal);
        Assert.DoesNotContain("die-with-parent", t, StringComparer.Ordinal);
        Assert.Equal(["/usr/bin/setpriv", "--pdeathsig", "KILL"], FloorV2.PidOneDeathSignal, StringComparer.Ordinal);
        Assert.EndsWith(Tail(Paths()), prefix, StringComparison.Ordinal);
        _ = Assert.Single(t, x => x is "/usr/bin/setpriv");
        _ = Assert.Single(t, x => x is "--pdeathsig");
        Assert.Equal(Array.IndexOf(t, "--") + 1, Array.IndexOf(t, "/usr/bin/setpriv"));
    }

    /// <summary>
    /// #331: the tool shell runs a fixed outer script as the namespace's pid 1 (<c>--as-pid-1</c> right after
    /// <c>--unshare-pid</c>), the model's command its <c>$1</c>; after the command it kills every leftover and exits with
    /// the command's status.
    /// </summary>
    [Fact]
    public void The_outer_script_is_pid_1_and_kills_every_leftover_after_the_command()
    {
        string prefix = FloorV2.SandboxPrefix(Spec(["Bash"]), Paths());
        string[] t = Tokens(prefix);

        Assert.Equal(Array.IndexOf(t, "--unshare-pid") + 1, Array.IndexOf(t, "--as-pid-1"));
        _ = Assert.Single(t, x => x is "--as-pid-1");
        Assert.Equal("/bin/bash -c \"$1\"; s=${PIPESTATUS[0]}; kill -KILL -1 2>&-; exit $s", FloorV2.ShellScript);
        Assert.DoesNotContain("/dev/null", FloorV2.ShellScript, StringComparison.Ordinal);
        Assert.Equal("lean-worker-shell", FloorV2.ShellScriptName);
        Assert.EndsWith(Tail(Paths()), prefix, StringComparison.Ordinal);
        Assert.Equal(1, prefix.Split(" -- ").Length - 1);
    }

    /// <summary>
    /// #331: the script is quoted as one word with no quote of its own, and the floor's wildcard (<c>?</c>, <c>*</c>)
    /// reads it literally.
    /// </summary>
    [Theory]
    [InlineData("'")]
    [InlineData("?")]
    [InlineData("*")]
    [InlineData("\\")]
    public void The_outer_script_holds_no_quote_wildcard_or_backslash(string c) =>
        Assert.DoesNotContain(c, FloorV2.ShellScript, StringComparison.Ordinal);

    [Fact]
    public void A_command_is_the_one_quoted_word_after_the_seccomp_redirection_so_the_scripts_first_argument()
    {
        SandboxPaths paths = Paths();
        string prefix = FloorV2.SandboxPrefix(Spec(["Bash"]), paths);
        const string command = "echo '" + FloorV2.ShellScript + "' lean-worker-shell; exit 3";

        Assert.Equal(prefix + " " + FloorV2.Quote(command), FloorV2.Wrapped(prefix, command));
        // bash takes the redirection out of the argument list, so the quoted word follows the script's name as $1.
        Assert.EndsWith(" lean-worker-shell 35< " + paths.Seccomp + " " + FloorV2.Quote(command), FloorV2.Wrapped(prefix, command), StringComparison.Ordinal);
    }

    /// <summary>
    /// #331: the launcher's own bwrap check (<c>V2WorkerChecks.RunsSandbox</c>) probes the prefix's pid head, so it does
    /// not accept a bwrap the guard (checkBwrap) would refuse: its argument list, read from the source, is the head's
    /// flags up to <c>--as-pid-1</c>, then the root, /dev and /proc of the head.
    /// </summary>
    [Fact]
    public void The_launchers_bwrap_probe_runs_the_prefixs_pid_head()
    {
        string[] t = Tokens(FloorV2.SandboxPrefix(Spec(["Bash"]), Paths()));
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "skills")))
        {
            dir = dir.Parent;
        }

        string checks = File.ReadAllText(Path.Combine(dir!.FullName, "skills", "lean-worker", "launcher", "V2WorkerChecks.cs"));
        string[] head = t[(Array.IndexOf(t, FloorV2.BwrapPath) + 1)..];

        Assert.Equal(["--new-session", "--unshare-pid", "--as-pid-1"], head[..3], StringComparer.Ordinal);
        Assert.Equal(["--unshare-ipc", "--seccomp", "35"], head[3..6], StringComparer.Ordinal);
        Assert.Equal(["--ro-bind", "/", "/", "--dev", "/dev", "--proc", "/proc"], head[6..13], StringComparer.Ordinal);
        // #334: the probe installs the filter too; #343: it starts pid 1 through the prefix's setpriv
        // (FloorV2.PidOneDeathSignal), so a host without either fails.
        string probe = string.Join(", ", head[..3].Select(x => "\"" + x + "\""))
            + ", \"--seccomp\", FloorV2.SeccompFd.ToString(CultureInfo.InvariantCulture), "
            + string.Join(", ", head[6..13].Select(x => "\"" + x + "\""));
        Assert.Contains("[" + probe + ", \"--\", .. FloorV2.PidOneDeathSignal, \"/bin/true\"]", checks, StringComparison.Ordinal);
        Assert.DoesNotContain("die-with-parent", checks, StringComparison.Ordinal);
    }

    /// <summary>
    /// Each section 9 requirement (and spec 8a's rows) and the token sequence that meets it; &lt;wt&gt;, &lt;tmp&gt;,
    /// &lt;home&gt; and &lt;sh&gt; stand for the worktree, the per-run tmp, the v2 home and the per-run HOME.
    /// </summary>
    public static TheoryData<string, string> Requirements()
    {
        return new()
        {
        { "no other process's environ, cmdline or mem; no ptrace or pidfd_getfd of the server (a new pid namespace)", "--unshare-pid" },
        { "the run client's /proc/<pid>/environ unreachable (an own /proc of the new namespace)", "--proc /proc" },
        { "no cgroup write under /sys/fs/cgroup (/sys read-only)", "--ro-bind /sys /sys" },
        { "no write under ~/.config/systemd or anywhere outside the binds (a read-only root)", "--ro-bind / /" },
        { "no TIOCSTI into the server's terminal", "--new-session" },
        { "the sandbox dies with the outer bwrap (pid 1's parent-death signal, #343)", "-- /usr/bin/setpriv --pdeathsig KILL /bin/bash -c" },
        { "a background process does not outlive its call (the outer script is the namespace's pid 1, #331)", "--unshare-pid --as-pid-1" },
        { "no System V IPC with the server", "--unshare-ipc" },
        // #238: no password variable, user bus address, BASH_ENV or ENV (#335) as none of the server's environment is
        // inherited (The_cleared_head_never_names_the_variable).
        { "none of the server's environment (#238)", "/usr/bin/env -i PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin SHELL=/bin/bash" },
        { "no ptrace or process_vm_writev inside the sandbox (#334)", "--unshare-ipc --seccomp 35" },
        { "the worktree writable", "--bind <wt> <wt>" },
        { "its .opencode an empty read-only folder", "--tmpfs <wt>/.opencode --remount-ro <wt>/.opencode" },
        { "a per-run /tmp", "--bind <tmp> /tmp" },
        { "a per-run HOME outside the v2 home", "--bind <sh> <sh>" },
        { "HOME and TMPDIR point at them", "--setenv HOME <sh> --setenv TMPDIR /tmp" },
        { "the XDG folders under the per-run HOME", "--setenv XDG_CONFIG_HOME <sh>/.config --setenv XDG_DATA_HOME <sh>/.local/share" },
        { "the XDG state and cache under the per-run HOME", "--setenv XDG_STATE_HOME <sh>/.local/state --setenv XDG_CACHE_HOME <sh>/.cache" },
        { "the v2 home unwritable and hidden, only its .gitconfig shown read-only", "--tmpfs <home> --ro-bind <home>/.gitconfig <home>/.gitconfig --remount-ro <home>" },
        { "the password file's folder hidden", "--tmpfs <pw> --remount-ro <pw>" },
        };
    }

    [Theory]
    [MemberData(nameof(Requirements))]
    public void Each_section_9_requirement_maps_to_its_flags(string requirement, string sequence)
    {
        SandboxPaths paths = Paths();
        string[] t = Tokens(FloorV2.SandboxPrefix(Spec(["Bash"]), paths));
        string[] expected = sequence.Replace("<wt>", _worktree, StringComparison.Ordinal).Replace("<tmp>", paths.Tmp, StringComparison.Ordinal)
            .Replace("<home>", _home, StringComparison.Ordinal).Replace("<sh>", paths.Home, StringComparison.Ordinal)
            .Replace("<pw>", Path.GetDirectoryName(_passwordFile), StringComparison.Ordinal).Split(' ');

        Assert.True(IndexOf(t, expected) >= 0, requirement + ": " + string.Join(' ', expected) + " is not in the prefix");
    }

    [Fact]
    public void Every_hiding_mount_comes_after_the_last_writable_bind()
    {
        SandboxPaths paths = Paths();
        string[] t = Tokens(FloorV2.SandboxPrefix(Spec(["Bash"], ["Bash(git commit:*)"]), paths));
        int lastBind = LastWritableBind(t);

        Assert.InRange(IndexOf(t, "--bind", paths.GitCopy, paths.GitCopy), 0, lastBind);
        Assert.True(IndexOf(t, "--tmpfs", _home) > lastBind);
        Assert.True(IndexOf(t, "--tmpfs", Path.GetDirectoryName(_passwordFile)!) > lastBind);
        string runtime = "/run/user/" + NativeMethods.EffectiveUid().ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (Directory.Exists(runtime))
        {
            Assert.True(IndexOf(t, "--tmpfs", runtime, "--remount-ro", runtime) > lastBind, "the user bus folder is not hidden after the binds");
        }

        Assert.True(Array.IndexOf(t, "--setenv") > lastBind);
    }

    [Fact]
    public void The_user_runtime_folder_is_hidden_only_when_it_exists()
    {
        string[] none = Tokens(FloorV2.SandboxPrefix(Spec(["Bash"]), Paths(uid: 3_999_999_999)));

        Assert.DoesNotContain(none, x => x.StartsWith("/run/user/", StringComparison.Ordinal));
    }

    [Fact]
    public void A_v2_home_without_a_gitconfig_is_hidden_whole()
    {
        File.Delete(Path.Combine(_home, ".gitconfig"));

        string[] t = Tokens(FloorV2.SandboxPrefix(Spec(["Bash"]), Paths()));

        Assert.True(IndexOf(t, "--tmpfs", _home, "--remount-ro", _home) >= 0);
    }

    [Fact]
    public void The_git_pins_are_set_back_in_the_cleared_environment()
    {
        string[] t = Tokens(FloorV2.SandboxPrefix(Spec(["Bash"]), Paths()));
        string[] head = t[2..Array.IndexOf(t, FloorV2.BwrapPath)];

        Assert.Contains("GIT_CONFIG_NOSYSTEM=1", head, StringComparer.Ordinal);
        Assert.Contains("GIT_CONFIG_GLOBAL=" + _home + "/.gitconfig", head, StringComparer.Ordinal);
        Assert.Contains("GIT_CONFIG_COUNT=" + V2Home.ServerGitPins.Count.ToString(System.Globalization.CultureInfo.InvariantCulture), head, StringComparer.Ordinal);
        for (int n = 0; n < V2Home.ServerGitPins.Count; n++)
        {
            string i = n.ToString(System.Globalization.CultureInfo.InvariantCulture);
            Assert.Contains("GIT_CONFIG_KEY_" + i + "=" + V2Home.ServerGitPins[n].Key, head, StringComparer.Ordinal);
            Assert.Contains("GIT_CONFIG_VALUE_" + i + "=" + V2Home.ServerGitPins[n].Value, head, StringComparer.Ordinal);
        }

        // No git variable after the head: a profile that does not write git gets no GIT_DIR.
        Assert.DoesNotContain(t[Array.IndexOf(t, FloorV2.BwrapPath)..], x => x.StartsWith("GIT_", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("OPENCODE_PASSWORD")]
    [InlineData("OPENCODE_SERVER_PASSWORD")]
    [InlineData("XDG_RUNTIME_DIR")]
    [InlineData("DBUS_SESSION_BUS_ADDRESS")]
    [InlineData("BASH_ENV")]
    [InlineData("ENV")]
    [InlineData("ANTHROPIC_API_KEY")]
    public void The_cleared_head_never_names_the_variable(string name)
    {
        string[] t = Tokens(FloorV2.SandboxPrefix(Spec(["Bash"], ["Bash(git:*)"]), Paths()));

        Assert.Equal([FloorV2.EnvPath, "-i"], t[..2], StringComparer.Ordinal);
        Assert.DoesNotContain(t, x => x == name || x.StartsWith(name + "=", StringComparison.Ordinal));
    }

    [Fact]
    public void Every_known_socket_on_this_machine_is_masked_after_the_binds()
    {
        string[] known =
        [
            "/run/docker.sock", "/var/run/docker.sock", "/run/podman/podman.sock", "/run/containerd/containerd.sock",
            "/run/containerd/containerd.sock.ttrpc", "/run/snapd.socket", "/run/snapd-snap.socket", "/run/dbus/system_bus_socket",
            "/run/libvirt/libvirt-sock", "/run/libvirt/virtqemud-sock", "/run/libvirt/libvirt-sock-ro",
        ];
        string[] t = Tokens(FloorV2.SandboxPrefix(Spec(["Bash"]), Paths()));
        int lastBind = LastWritableBind(t);

        foreach (string socket in known)
        {
            int at = IndexOf(t, "--ro-bind", "/dev/null", socket);
            if (SocketHere(socket))
            {
                Assert.True(at > lastBind, socket + " is not masked after the binds");
            }
            else
            {
                Assert.True(at < 0, socket + " is masked but is not a socket here");
            }
        }
    }

    /// <summary>
    /// Whether <paramref name="path"/> is a socket the user can reach: the production rule, where EACCES on the path
    /// (a folder the user cannot search) reads as absent and gets no mask.
    /// </summary>
    private static bool SocketHere(string path)
    {
        try { return NativeMethods.EntryOf(path)?.Type is EntryType.Other; }
        catch (NativeCallException ex) when (ex.Errno is NativeCallException.Eacces)
        {
            return false;
        }
    }

    /// <summary>
    /// A known socket path the user cannot examine (Fedora with podman: <c>/run/podman</c> is root-only, so statx of
    /// <c>/run/podman/podman.sock</c> fails with EACCES) is a socket the user cannot connect to either: it needs no mask
    /// and must not refuse the sandbox (P3-05 test run: KnownSockets lets PluginPins.Entry's exception through, which
    /// refuses every v2 run with a shell tool on such a host).
    /// </summary>
    [Fact]
    public void A_known_socket_path_the_user_cannot_examine_does_not_refuse_the_sandbox() =>
        Assert.Null(Record.Exception(() => FloorV2.SandboxPrefix(Spec(["Bash"]), Paths())));

    // ---- git ----

    [Theory]
    [InlineData("acceptEdits", "", false)]
    [InlineData("acceptEdits", "Bash(git status:*)|Bash(git diff:*)|Bash(git log:*)|Bash(git show:*)", false)]
    [InlineData("acceptEdits", "Bash(git blame:*)|Bash(git rev-parse:*)|Bash(git ls-files:*)|Bash(git grep:*)|Bash(ls:*)", false)]
    [InlineData("acceptEdits", "Bash(git commit:*)", true)]
    [InlineData("acceptEdits", "Bash(git:*)", true)]
    [InlineData("acceptEdits", "Bash(git)", true)]
    [InlineData("acceptEdits", "Bash(git*)", true)]
    [InlineData("acceptEdits", "Bash(git statuses:*)", true)]
    [InlineData("bypassPermissions", "", true)]
    public void Git_is_writable_only_for_a_git_writing_profile_or_bypass(string mode, string allowed, bool writable) =>
        Assert.Equal(writable, FloorV2.GitWritable(Spec(["Bash"], [.. allowed.Split('|', StringSplitOptions.RemoveEmptyEntries)], mode: mode)));

    [Fact]
    public void A_read_only_profile_binds_dot_git_read_only_and_nothing_under_it_writable()
    {
        string dotGit = Path.Combine(_worktree, ".git");
        string[] t = Tokens(FloorV2.SandboxPrefix(Spec(["Bash"], ["Bash(git status:*)"]), Paths()));

        Assert.True(IndexOf(t, "--ro-bind", dotGit, dotGit) > IndexOf(t, "--bind", _worktree, _worktree));
        Assert.DoesNotContain(Enumerable.Range(0, t.Length - 1), i => t[i] is "--bind" && t[i + 1].StartsWith(dotGit, StringComparison.Ordinal));
    }

    [Fact]
    public void A_git_writing_profile_binds_only_the_private_copy_writable_never_the_real_git_dir()
    {
        string dotGit = Path.Combine(_worktree, ".git");
        SandboxPaths paths = Paths();
        string[] t = Tokens(FloorV2.SandboxPrefix(Spec(["Bash"], ["Bash(git commit:*)"]), paths));

        Assert.Equal([_worktree, paths.GitCopy, paths.Tmp, paths.Home], WritableSources(t), StringComparer.Ordinal);
        Assert.True(IndexOf(t, "--bind", paths.GitCopy, paths.GitCopy) > IndexOf(t, "--ro-bind", dotGit, dotGit));
        Assert.True(IndexOf(t,
            "--setenv", "GIT_DIR", paths.GitCopy, "--setenv", "GIT_WORK_TREE", _worktree,
            "--setenv", "GIT_OBJECT_DIRECTORY", paths.GitCopy + "/objects",
            "--setenv", "GIT_ALTERNATE_OBJECT_DIRECTORIES", dotGit + "/objects",
            "--") > 0, "the git environment is not the last thing before --");
    }

    [Fact]
    public void An_allow_list_entry_that_does_not_exist_is_not_bound()
    {
        string dotGit = Path.Combine(_worktree, ".git");
        File.Delete(Path.Combine(dotGit, "ORIG_HEAD"));
        File.Delete(Path.Combine(dotGit, "packed-refs"));

        string prefix = FloorV2.SandboxPrefix(Spec(["Bash"], ["Bash(git:*)"]), Paths());

        Assert.DoesNotContain("ORIG_HEAD", prefix, StringComparison.Ordinal);
        Assert.DoesNotContain("packed-refs", prefix, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("0123456789012345678901234567890123456789")]
    [InlineData("ref: refs/heads/../../config")]
    [InlineData("ref: refs/heads/a b")]
    [InlineData("ref: refs/tags/v1")]
    public void A_detached_or_odd_head_binds_no_branch_ref(string head)
    {
        string dotGit = Path.Combine(_worktree, ".git");
        File.WriteAllText(Path.Combine(dotGit, "HEAD"), head + "\n");

        SandboxPaths paths = Paths();
        string prefix = FloorV2.SandboxPrefix(Spec(["Bash"], ["Bash(git:*)"]), paths);

        Assert.DoesNotContain(dotGit + "/refs/", prefix, StringComparison.Ordinal);
        Assert.DoesNotContain(dotGit + "/config", prefix, StringComparison.Ordinal);
        // #234: no branch to land a commit on, so no private copy either.
        Assert.DoesNotContain(paths.GitCopy, prefix, StringComparison.Ordinal);
        Assert.DoesNotContain("GIT_DIR", prefix, StringComparison.Ordinal);
    }

    [Fact]
    public void An_absent_dot_git_is_masked_with_an_empty_read_only_folder()
    {
        string bare = ResolvedPath.Of(_dirs.Create("lw-fv2-nogit"));
        string dotGit = Path.Combine(bare, ".git");

        string[] t = Tokens(FloorV2.SandboxPrefix(Spec(["Bash"], ["Bash(git:*)"]), Paths(worktree: bare)));

        Assert.True(IndexOf(t, "--tmpfs", dotGit, "--remount-ro", dotGit) > IndexOf(t, "--bind", bare, bare));
    }

    // ---- an empty .git folder (P3-05 fix round 6: the mask's leftover mount point) ----

    [Fact]
    public void An_empty_dot_git_folder_is_masked_like_an_absent_one()
    {
        string wt = ResolvedPath.Of(_dirs.Create("lw-fv2-emptygit"));
        string dotGit = Directory.CreateDirectory(Path.Combine(wt, ".git")).FullName;

        string[] t = Tokens(FloorV2.SandboxPrefix(Spec(["Bash"], ["Bash(git:*)"]), Paths(worktree: wt)));

        Assert.True(IndexOf(t, "--tmpfs", dotGit, "--remount-ro", dotGit) > IndexOf(t, "--bind", wt, wt));
        Assert.Equal(-1, IndexOf(t, "--ro-bind", dotGit, dotGit));
    }

    [Theory]
    [InlineData(".keep")]
    [InlineData("HEAD")]
    public void A_dot_git_folder_with_one_entry_is_bound_read_only_not_masked(string entry)
    {
        string wt = ResolvedPath.Of(_dirs.Create("lw-fv2-onegit"));
        string dotGit = Directory.CreateDirectory(Path.Combine(wt, ".git")).FullName;
        File.WriteAllText(Path.Combine(dotGit, entry), "x\n");

        string[] t = Tokens(FloorV2.SandboxPrefix(Spec(["Bash"]), Paths(worktree: wt)));

        Assert.True(IndexOf(t, "--ro-bind", dotGit, dotGit) >= 0);
        Assert.Equal(-1, IndexOf(t, "--tmpfs", dotGit));
    }

    /// <summary>
    /// Fail closed: a <c>.git</c> folder that cannot be listed is never masked as absent. Today the prefix is refused
    /// (statx of <c>.git/commondir</c> fails with EACCES) rather than built with the read-only bind the AddGitBinds
    /// comment names; either is closed, so the case accepts both.
    /// </summary>
    [Fact]
    public void A_dot_git_folder_that_cannot_be_listed_is_never_masked_as_absent()
    {
        Assert.SkipWhen(Environment.IsPrivilegedProcess, "running as root: chmod 000 does not stop a privileged process from listing");
        string wt = ResolvedPath.Of(_dirs.Create("lw-fv2-lockedgit"));
        string dotGit = Directory.CreateDirectory(Path.Combine(wt, ".git")).FullName;
        File.SetUnixFileMode(dotGit, UnixFileMode.None);
        try
        {
            string? prefix = null;
            Exception? refused = Record.Exception(() => prefix = FloorV2.SandboxPrefix(Spec(["Bash"]), Paths(worktree: wt)));

            if (refused is not null)
            {
                Assert.Contains(dotGit, Assert.IsType<LaunchException>(refused).Message, StringComparison.Ordinal);
                return;
            }

            string[] t = Tokens(prefix!);
            Assert.True(IndexOf(t, "--ro-bind", dotGit, dotGit) >= 0);
            Assert.Equal(-1, IndexOf(t, "--tmpfs", dotGit));
        }
        finally
        {
            File.SetUnixFileMode(dotGit, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public void IsEmptyFolder_is_true_for_an_empty_folder() => Assert.True(FloorV2.IsEmptyFolder(_dirs.Create("lw-fv2-empty")));

    [Theory]
    [InlineData(".hidden-file")]
    [InlineData(".hidden-folder")]
    [InlineData("a-link-to-a-folder")]
    [InlineData("a-dangling-link")]
    public void IsEmptyFolder_is_false_for_a_folder_with_one_entry_of_any_kind(string entry)
    {
        string dir = _dirs.Create("lw-fv2-one");
        string path = Path.Combine(dir, entry);
        if (entry is ".hidden-file")
        {
            File.WriteAllText(path, "x");
        }
        else if (entry is ".hidden-folder")
        {
            _ = Directory.CreateDirectory(path);
        }
        else if (entry is "a-link-to-a-folder")
        {
            _ = Directory.CreateSymbolicLink(path, _dirs.Create("lw-fv2-target"));
        }
        else
        {
            _ = File.CreateSymbolicLink(path, Path.Combine(dir, "not-there"));
        }

        Assert.False(FloorV2.IsEmptyFolder(dir));
    }

    [Fact]
    public void IsEmptyFolder_is_null_for_a_folder_that_cannot_be_listed()
    {
        Assert.SkipWhen(Environment.IsPrivilegedProcess, "running as root: chmod 000 does not stop a privileged process from listing");
        string dir = _dirs.Create("lw-fv2-locked");
        File.WriteAllText(Path.Combine(dir, "x"), "x");
        File.SetUnixFileMode(dir, UnixFileMode.None);
        try
        {
            Assert.Null(FloorV2.IsEmptyFolder(dir));
        }
        finally
        {
            File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public void A_dot_git_that_is_a_link_is_refused()
    {
        string linked = ResolvedPath.Of(_dirs.Create("lw-fv2-linkgit"));
        _ = Directory.CreateSymbolicLink(Path.Combine(linked, ".git"), Path.Combine(_worktree, ".git"));

        LaunchException ex = Assert.Throws<LaunchException>(() => FloorV2.SandboxPrefix(Spec(["Bash"]), Paths(worktree: linked)));

        Assert.Contains("neither a folder nor a gitdir file", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_linked_worktree_binds_its_git_dir_and_the_common_dir_read_only_and_writes_only_the_private_copy()
    {
        string common = Path.Combine(_worktree, ".git");
        string own = Path.Combine(common, "worktrees", "w1");
        _ = Directory.CreateDirectory(Path.Combine(own, "logs"));
        File.WriteAllText(Path.Combine(own, "HEAD"), "ref: refs/heads/run\n");
        File.WriteAllText(Path.Combine(own, "commondir"), "../..\n");
        File.WriteAllText(Path.Combine(common, "refs", "heads", "run"), new string('b', 40) + "\n");
        string linked = ResolvedPath.Of(_dirs.Create("lw-fv2-linked"));
        File.WriteAllText(Path.Combine(linked, ".git"), "gitdir: " + own + "\n");

        SandboxPaths paths = Paths(worktree: linked);
        string[] t = Tokens(FloorV2.SandboxPrefix(Spec(["Bash"], ["Bash(git:*)"]), paths));

        string dotGit = Path.Combine(linked, ".git");
        Assert.True(IndexOf(t, "--ro-bind", dotGit, dotGit) >= 0);
        Assert.True(IndexOf(t, "--ro-bind", own, own) >= 0);
        Assert.True(IndexOf(t, "--ro-bind", common, common) >= 0);
        Assert.Equal([linked, paths.GitCopy, paths.Tmp, paths.Home], WritableSources(t), StringComparer.Ordinal);
        Assert.True(IndexOf(t, "--setenv", "GIT_DIR", paths.GitCopy, "--setenv", "GIT_WORK_TREE", linked) >= 0);
        Assert.True(IndexOf(t, "--setenv", "GIT_ALTERNATE_OBJECT_DIRECTORIES", common + "/objects") >= 0);
    }

    // ---- the private git dir copy (#234) ----

    [Fact]
    public void The_private_copy_carries_head_index_and_refs_and_never_config_hooks_or_info()
    {
        string dotGit = Path.Combine(_worktree, ".git");
        File.WriteAllText(Path.Combine(dotGit, "hooks", "pre-commit"), "x\n");
        File.WriteAllText(Path.Combine(dotGit, "info", "exclude"), "x\n");
        SandboxPaths paths = Paths();

        FloorV2.GitCopySource? source = FloorV2.CreateGitCopy(paths);

        Assert.Equal("main", source?.Branch);
        IEnumerable<string> files = Directory.EnumerateFiles(paths.GitCopy, "*", SearchOption.AllDirectories);
        string[] copied = [.. files.Select(f => Path.GetRelativePath(paths.GitCopy, f)).Order(StringComparer.Ordinal)];
        Assert.Equal(["HEAD", "index", "packed-refs", "refs/heads/main"], copied, StringComparer.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(paths.GitCopy, "objects")));
    }

    [Fact]
    public void A_linked_ref_refuses_the_private_copy()
    {
        _ = File.CreateSymbolicLink(Path.Combine(_worktree, ".git", "refs", "heads", "planted"), _passwordFile);

        LaunchException ex = Assert.Throws<LaunchException>(() => FloorV2.CreateGitCopy(Paths()));

        Assert.Contains("is not a regular file", ex.Message, StringComparison.Ordinal);
    }

    // ---- the seccomp filter (#334): its bytes, run the way the kernel runs a classic-BPF program ----

    private const uint X64 = 0xC000003Eu;
    private const uint Arm64 = 0xC00000B7u;
    private const uint Ia32 = 0x40000003u;
    private const uint Allow = 0x7fff0000u;
    private const uint Eperm = 0x00050001u;

    private static uint Verdict(byte[] filter, uint arch, uint nr)
    {
        uint a = 0;
        for (int i = 0; i < filter.Length / 8;)
        {
            ushort code = BitConverter.ToUInt16(filter, i * 8);
            byte jt = filter[(i * 8) + 2];
            byte jf = filter[(i * 8) + 3];
            uint k = BitConverter.ToUInt32(filter, (i * 8) + 4);
            switch (code)
            {
                case 0x20:
                    {
                        a = k switch { 0 => nr, 4 => arch, _ => throw new InvalidOperationException("a load of offset " + k.ToString(System.Globalization.CultureInfo.InvariantCulture)) };
                        i++;
                        break;
                    }

                case 0x15:
                    {
                        i += 1 + (a == k ? jt : jf);
                        break;
                    }

                case 0x35:
                    {
                        i += 1 + (a >= k ? jt : jf);
                        break;
                    }

                case 0x06:
                    return k;
                default:
                    throw new InvalidOperationException("an unknown opcode " + code);
            }
        }

        throw new InvalidOperationException("the program ran off its end");
    }

    [Theory]
    [InlineData(X64, 101u, Eperm)]            // ptrace
    [InlineData(X64, 311u, Eperm)]            // process_vm_writev
    [InlineData(X64, 0x40000000u, Eperm)]     // x32: the first number
    [InlineData(X64, 0x40000209u, Eperm)]     // x32 ptrace (521)
    [InlineData(X64, 0x3FFFFFFFu, Allow)]
    [InlineData(X64, 0u, Allow)]
    [InlineData(X64, 117u, Allow)]            // Arm64's ptrace number is another call here
    [InlineData(Ia32, 26u, Eperm)]            // int 0x80 ptrace
    [InlineData(Ia32, 348u, Eperm)]           // int 0x80 process_vm_writev
    [InlineData(Ia32, 0u, Eperm)]             // every call of an emulation table
    [InlineData(Arm64, 117u, Eperm)]
    [InlineData(Arm64, 271u, Eperm)]
    [InlineData(Arm64, 101u, Allow)]
    [InlineData(Arm64, 0u, Allow)]
    public void The_seccomp_filter_decides_by_architecture_first_and_then_by_number(uint arch, uint nr, uint verdict) =>
        Assert.Equal(verdict, Verdict(FloorV2.SeccompFilter(), arch, nr));

    [Fact]
    public void The_seccomp_filter_is_fourteen_instructions_that_load_the_architecture_first()
    {
        byte[] filter = FloorV2.SeccompFilter();

        Assert.Equal(14 * 8, filter.Length);
        Assert.Equal([0x20, 0, 0, 0, 4, 0, 0, 0], filter[..8]);
        Assert.Equal(0x06, filter[^8]);
    }

    [Fact]
    public void The_sandbox_folders_hold_the_seccomp_filter_written_over_a_planted_link_without_following_it()
    {
        SandboxPaths paths = Paths();
        _ = Directory.CreateDirectory(paths.Root);
        _ = File.CreateSymbolicLink(paths.Seccomp, _passwordFile);

        FloorV2.CreateSandboxFolders(paths);

        Assert.Equal(FloorV2.SeccompFilter(), File.ReadAllBytes(paths.Seccomp));
        Assert.Null(new FileInfo(paths.Seccomp).LinkTarget);
        Assert.Equal("pw\n", File.ReadAllText(_passwordFile));
    }

    /// <summary>
    /// #334: the one <c>ptrace_scope</c> row that has a seam, this host's: refused below 1, accepted from 1.
    /// </summary>
    [Fact]
    public void The_ptrace_scope_check_answers_for_this_hosts_value()
    {
        const string file = "/proc/sys/kernel/yama/ptrace_scope";
        int? scope = File.Exists(file) ? int.Parse(File.ReadAllText(file).Trim(), System.Globalization.CultureInfo.InvariantCulture) : null;

        string? problem = V2WorkerChecks.PtraceScopeProblem();

        if (scope >= 1)
        {
            Assert.Null(problem);
        }
        else
        {
            Assert.Contains("(#334)", problem, StringComparison.Ordinal);
        }
    }

    // ---- RefuseOverlaps (m3) and the paths the prefix takes ----

    [Fact]
    public void A_worktree_inside_the_v2_home_is_refused()
    {
        string inside = Directory.CreateDirectory(Path.Combine(_home, "work")).FullName;

        LaunchException ex = Assert.Throws<LaunchException>(() => FloorV2.SandboxPrefix(Spec(["Bash"]), Paths(worktree: inside)));

        Assert.Contains("cannot keep tool shells out of what it must hide or protect", ex.Message, StringComparison.Ordinal);
        Assert.Contains("lies in " + _home, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_worktree_holding_the_v2_home_is_refused()
    {
        string home = Directory.CreateDirectory(Path.Combine(_worktree, "v2home")).FullName;

        LaunchException ex = Assert.Throws<LaunchException>(() => FloorV2.SandboxPrefix(Spec(["Bash"]), Paths(home: home)));

        Assert.Contains("holds " + home, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_worktree_holding_the_password_folder_is_refused()
    {
        LaunchException ex = Assert.Throws<LaunchException>(() =>
            FloorV2.SandboxPrefix(Spec(["Bash"]), Paths(worktree: Path.GetDirectoryName(Path.GetDirectoryName(_passwordFile)))));

        Assert.Contains("holds " + Path.GetDirectoryName(_passwordFile), ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_run_dir_inside_the_v2_home_is_refused_as_its_sandbox_tmp_and_home_would_be_writable_there()
    {
        string runDir = Directory.CreateDirectory(Path.Combine(_home, "runs", "r1")).FullName;

        LaunchException ex = Assert.Throws<LaunchException>(() => FloorV2.SandboxPrefix(Spec(["Bash"]), Paths(runDir: runDir)));

        Assert.Contains(Path.Combine(runDir, "sandbox", "tmp") + " lies in " + _home, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_worktree_reached_through_a_link_into_the_v2_home_is_refused_by_its_real_path()
    {
        string inside = Directory.CreateDirectory(Path.Combine(_home, "work")).FullName;
        string link = Path.Combine(_dirs.Create("lw-fv2-wl"), "wt");
        _ = Directory.CreateSymbolicLink(link, inside);

        _ = Assert.Throws<LaunchException>(() => FloorV2.SandboxPrefix(Spec(["Bash"]), Paths(worktree: link)));
    }

    // ---- #397: the per-run /tmp bind would cover a worktree or git copy under /tmp ----

    /// <summary>
    /// A link outside <c>/tmp</c> to <c>/tmp</c> itself: the real-path route in, with nothing written there.
    /// </summary>
    private string LinkToTmp()
    {
        string link = Path.Combine(_dirs.Create("lw-fv2-totmp"), "link");
        _ = Directory.CreateSymbolicLink(link, "/tmp");
        return link;
    }

    private static string HiddenByTmp(string path) =>
        path + " lies under /tmp, which the sandbox's per-run /tmp bind covers after the worktree and git-copy binds, so the tool shell would start in an empty folder: no v2 run starts there (#397)";

    [Theory]
    [InlineData("/tmp")]
    [InlineData("/tmp/lw-fv2-no-such/wt")]
    public void A_worktree_at_or_under_tmp_is_refused(string worktree)
    {
        LaunchException ex = Assert.Throws<LaunchException>(() => FloorV2.SandboxPrefix(Spec(["Bash"]), Paths(worktree: worktree)));

        Assert.Equal(HiddenByTmp(worktree), ex.Message);
    }

    [Theory]
    [InlineData("", "/tmp")]
    [InlineData("lw-fv2-no-such", "/tmp/lw-fv2-no-such")]
    public void A_worktree_reached_through_a_link_into_tmp_is_refused_by_its_real_path(string below, string real)
    {
        string worktree = Path.TrimEndingDirectorySeparator(Path.Combine(LinkToTmp(), below));

        LaunchException ex = Assert.Throws<LaunchException>(() => FloorV2.SandboxPrefix(Spec(["Bash"]), Paths(worktree: worktree)));

        Assert.Equal(HiddenByTmp(real), ex.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_private_git_dir_copy_under_tmp_is_refused_as_written_and_by_its_real_path(bool throughLink)
    {
        string runDir = Path.Combine(throughLink ? LinkToTmp() : "/tmp", "lw-fv2-no-such-run");

        LaunchException ex = Assert.Throws<LaunchException>(() => FloorV2.SandboxPrefix(Spec(["Bash"], ["Bash(git commit:*)"]), Paths(runDir: runDir)));

        Assert.Equal(HiddenByTmp("/tmp/lw-fv2-no-such-run/sandbox/git"), ex.Message);
    }

    [Theory]
    [InlineData("parent/.worktrees/repo/track")]
    [InlineData("rig")]
    public void A_worktree_and_git_copy_outside_tmp_are_not_refused(string layout)
    {
        string root = Path.Combine("/var/tmp", "lw-fv2-rig-" + Guid.NewGuid().ToString("N"));
        _dirs.Track(root);
        string worktree = Directory.CreateDirectory(Path.Combine(root, layout)).FullName;
        MakeGitDir(Path.Combine(worktree, ".git"), "main");
        string runDir = Directory.CreateDirectory(Path.Combine(root, "run")).FullName;

        string[] t = Tokens(FloorV2.SandboxPrefix(Spec(["Bash"], ["Bash(git commit:*)"]), Paths(worktree: worktree, runDir: runDir)));

        Assert.True(IndexOf(t, "--setenv", "GIT_DIR", Path.Combine(runDir, "sandbox", "git")) >= 0, "not in git-copy mode");
    }

    /// <summary>
    /// #348: bash's start-up inputs stay off the allow-list <c>env -i</c> starts the sandbox head with.
    /// </summary>
    [Fact]
    public void The_allow_list_names_none_of_bashs_start_up_inputs()
    {
        Assert.DoesNotContain(FloorV2.SandboxEnvironment(_home).Select(pair => pair.Split('=')[0]), name =>
            name.StartsWith("BASH_FUNC_", StringComparison.Ordinal) || name is "SHELLOPTS" or "BASHOPTS" or "PS4");
    }

    [Theory]
    [InlineData("a b")]
    [InlineData("a'b")]
    [InlineData("a*b")]
    [InlineData("a$b")]
    public void A_path_the_prefix_cannot_take_unquoted_is_refused(string name)
    {
        string odd = Directory.CreateDirectory(Path.Combine(_dirs.Create("lw-fv2-odd"), name)).FullName;

        LaunchException ex = Assert.Throws<LaunchException>(() => FloorV2.SandboxPrefix(Spec(["Bash"]), Paths(worktree: odd)));

        Assert.Contains("holds a character the tool-shell sandbox does not take", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_sandbox_folders_are_made_mode_700_under_the_run_dir()
    {
        SandboxPaths paths = Paths();

        FloorV2.CreateSandboxFolders(paths);

        Assert.Equal(Path.Combine(_runDir, "sandbox"), paths.Root);
        Assert.All((string[])[paths.Root, paths.Home, paths.Tmp], f =>
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(f)));
    }
}
