using System.Globalization;
using System.Runtime.Versioning;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// P3-12 (spec R1, R2, C1-C5): the TypeScript cases of <c>lean-worker-reload</c>
/// (<c>tests/LeanWorker.Tests/reload/reload-runner.ts</c>, run once per class by <see cref="ReloadRun"/>) against the
/// shipped plugin installed in a temp v2 home: which sessions are acted on, C1's fill from the last step, R1's step as
/// the newest finished assistant message of the session's messages read in the check (the step event only a cache, a
/// failed or invalid read blocking as <c>step-read</c>), the paged message read and its bounds, the line from
/// the launcher command and its cache, the one steer and the block at the line, fail closed per cause, the concurrency
/// rules, the 1000-session bound, the password, and the plugin's own defaults (GET /api/model on a loopback server, the
/// command as a real script, the line files' real stamps), and the P3-12 review's fixes ("review M2:", "review M3:",
/// "review minor:"). The cases are grouped by their name's prefix, one fact per group.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class ReloadPluginTests(ReloadRun run) : IClassFixture<ReloadRun>
{
    private static readonly string[] _prefixes = ["load:", "scope:", "C1:", "R1", "message read:", "line:", "R2", "fail closed:", "concurrency:", "bound:", "password:", "GET /api/model:", "command:", "stamp:", "review M2:", "review M3:", "review minor:"];

    /// <summary>
    /// Fails with every case of <paramref name="prefix"/> that did not pass; at least <paramref name="atLeast"/> such
    /// cases must have run.
    /// </summary>
    private void AssertGroup(string prefix, int atLeast) =>
        GuardRig.AssertAllPassed(run.Results.Where(r => r.Key.StartsWith(prefix, StringComparison.Ordinal)).ToDictionary(StringComparer.Ordinal), atLeast);

    [Fact]
    public void The_plugin_loads_with_only_its_two_hooks_node_imports_and_the_state_seam() => AssertGroup("load:", 4);

    [Fact]
    public void Only_root_orchestrator_sessions_are_acted_on_workers_children_and_unreadable_metadata_are_untouched() => AssertGroup("scope:", 4);

    [Fact]
    public void The_fill_is_the_last_steps_five_fields_over_min_input_context_and_no_step_means_no_check() => AssertGroup("C1:", 5);

    [Fact]
    public void The_step_is_the_newest_finished_message_read_in_the_check_the_event_only_a_cache_and_a_bad_read_blocks_as_step_read() => AssertGroup("R1", 6);

    [Fact]
    public void The_message_read_pages_by_cursor_at_most_100_pages_within_its_size_and_time_and_fails_closed_on_a_bad_answer() => AssertGroup("message read:", 6);

    [Fact]
    public void The_line_comes_from_the_launcher_command_by_exact_argv_cached_until_a_line_file_changes() => AssertGroup("line:", 3);

    [Fact]
    public void At_39_percent_no_steer_at_41_one_steer_then_only_the_handoff_is_reachable() => AssertGroup("R2", 4);

    [Fact]
    public void An_invalid_line_file_no_launcher_or_an_unknown_limit_blocks_with_one_steer_per_cause_until_fixed() => AssertGroup("fail closed:", 6);

    [Fact]
    public void Overlapping_checks_failed_or_slow_steers_and_a_bad_event_stream_never_send_two_steers_or_block() => AssertGroup("concurrency:", 7);

    [Fact]
    public void At_most_1000_session_states_are_kept_the_oldest_unblocked_dropped_first() => AssertGroup("bound:", 1);

    [Fact]
    public void No_password_reaches_a_log_a_steer_a_refusal_or_the_command() => AssertGroup("password:", 1);

    [Fact]
    public void The_plugins_own_model_request_command_run_and_line_file_stamps_work_as_specified()
    {
        AssertGroup("GET /api/model:", 2);
        AssertGroup("command:", 1);
        AssertGroup("stamp:", 1);
    }

    [Fact]
    public void A_steer_has_a_fixed_id_is_not_sent_when_listed_and_a_tool_call_after_a_reload_waits_for_one_check() => AssertGroup("review M2:", 4);

    [Fact]
    public void A_failed_session_read_blocks_a_known_orchestrator_and_leaves_an_unknown_session_unclassified() => AssertGroup("review M3:", 2);

    [Fact]
    public void A_no_step_read_after_a_step_the_unawaited_steer_its_expiry_one_steer_per_cause_the_seams_key_and_the_handoff_length_hold() => AssertGroup("review minor:", 6);

    [Fact]
    public void Every_runner_case_belongs_to_a_group_and_all_ran()
    {
        Assert.All(run.Results.Keys, k => Assert.Contains(_prefixes, p => k.StartsWith(p, StringComparison.Ordinal)));
        Assert.True(run.Results.Count >= 63, "only " + run.Results.Count.ToString(CultureInfo.InvariantCulture) + " reload cases ran");
    }
}
