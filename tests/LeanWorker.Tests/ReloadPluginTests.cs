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
/// "review minor:"). P3-13 (#196 part 2): R3's trigger and succession, R4's three causes, two instances sharing the
/// drive chain, the resumption by a reloaded instance and by the scan, #279, #282, #283 and R5's compaction hook. The
/// P3-13 fix: a drive read that keeps failing decides R4 by its clock ("R4 stall:"), LEAN_WORKER_RELOAD_WAIT_SECONDS
/// ("R4 wait:"), the successor's model and agent ("R3 model:"), R5 adding the handoff to the request's system or
/// messages, and the metadata to inherit checked at the trigger. The P3-13 review's fixes ("succession review"): M1 no
/// cause once the successor's step was seen, M2 only a step after the listed prompt, M3 a no-handoff only after a 404
/// (twice the wait while the successor cannot be read), M3 b reloadFailed re-read with the successor abandoned, M4 a
/// non-orchestrator's state dropped, m4 the read after the last create, m5 the hooks' trigger. P3-13 fix 3: M1' the
/// succession marks shared by every instance and reload, successor-first-step only after a re-read of the successor's
/// messages, n1/n3 the R4 sweep of an unprompted or stepless successor (retried until settled), n5 the archive straight
/// after a seen step, and the edge of one instance's failing reloadFailed write. P3-13 fix 4 ("R4 shared"): the decided
/// R4 {cause, at} shared beside the sweep mark and adopted by every instance (tool guard, check, drive, a reload), a
/// failing write that still sweeps, a failing sweep that never blocks, one cause per succession. Reload pack R2: an
/// instance drives until a newer instance's hook fired (#291), the crossing's clock (#292), the interrupt (#300), one
/// step rule (#301), the re-read's clock (#302), the sweep's settling (#303), the clocks reset (#304), the successor read
/// before the archive (#305). The cases are grouped by their name's prefix, one fact per group.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class ReloadPluginTests(ReloadRun run) : IClassFixture<ReloadRun>
{
    private static readonly string[] _prefixes = ["load:", "scope:", "C1:", "R1", "message read:", "line:", "R2", "fail closed:", "concurrency:", "bound:", "password:", "GET /api/model:", "command:", "stamp:", "review M2:", "review M3:", "review minor:",
        "R3 trigger:", "R3 succession:", "R4 no-handoff:", "R4:", "R4 successor-create:", "R4 successor-first-step:", "idempotence:", "resume:", "#279:", "#282:", "#283:", "R5:",
        "R4 stall:", "R4 wait:", "R3 model:",
        "succession review M1:", "succession review M2:", "succession review M3 a:", "succession review M3 b:", "succession review abandon:",
        "succession review m4:", "succession review m5:", "succession review M4:",
        "succession review M1' a:", "succession review M1' b:", "succession review n1:", "succession review n3:", "succession review n5:", "succession review edge:",
        "R4 shared read:", "R4 shared sweep:", "R4 shared check:", "R4 shared reload:", "R4 shared failing sweep:", "R4 shared abandon:", "R4 shared guard:",
        "#289:", "#290:", "#293:", "#294:", "#298:", "#299:",
        "#291:", "#292:", "#300:", "#301:", "#302:", "#303:", "#304:", "#305:",
        "#278:", "#280:", "#281:", "#284:", "#328:", "#329:", "#330:",
        "R9 hold:", "R9 gate:", "R9 revert:", "R9 keys:",
    ];

    /// <summary>
    /// Fails with every case of <paramref name="prefix"/> that did not pass; at least <paramref name="atLeast"/> such
    /// cases must have run.
    /// </summary>
    private void AssertGroup(string prefix, int atLeast) =>
        GuardRig.AssertAllPassed(run.Results.Where(r => r.Key.StartsWith(prefix, StringComparison.Ordinal)).ToDictionary(StringComparer.Ordinal), atLeast);

    [Fact]
    public void The_plugin_loads_with_only_its_four_hooks_node_imports_and_the_state_seam() => AssertGroup("load:", 4);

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

    // ---- P3-13 ----

    [Fact]
    public void R3_starts_only_after_a_successful_write_of_exactly_the_handoff_that_reads_back_non_empty_and_the_turns_end_from_the_hooks_or_the_read() => AssertGroup("R3 trigger:", 4);

    [Fact]
    public void R3_creates_the_deterministic_successor_confirms_it_prompts_it_until_listed_waits_for_its_first_step_in_the_read_and_archives_confirmed() => AssertGroup("R3 succession:", 4);

    [Fact]
    public void R4_no_handoff_after_10_minutes_unblocks_and_writes_reloadFailed_whole_and_confirmed_never_at_the_line_again()
    {
        AssertGroup("R4 no-handoff:", 2);
        AssertGroup("R4:", 1);
    }

    [Fact]
    public void R4_successor_create_after_3_failed_attempts_or_a_wrong_successor_and_successor_first_step_unblock_with_their_cause()
    {
        AssertGroup("R4 successor-create:", 2);
        AssertGroup("R4 successor-first-step:", 1);
    }

    [Fact]
    public void Two_instances_sharing_the_drive_chain_create_one_successor_and_archive_once() => AssertGroup("idempotence:", 1);

    [Fact]
    public void A_reloaded_instance_or_the_scan_resumes_the_succession_from_the_servers_state() => AssertGroup("resume:", 2);

    [Fact]
    public void Issue_279_an_undelivered_line_steer_is_posted_again_with_its_id_after_the_turns_end() => AssertGroup("#279:", 1);

    [Fact]
    public void Issue_282_a_probe_takes_the_newest_steps_model_and_never_steers() => AssertGroup("#282:", 1);

    [Fact]
    public void Issue_283_the_session_read_is_bounded_and_falls_back_to_the_servers_get() => AssertGroup("#283:", 1);

    [Fact]
    public void R5_the_compaction_hook_adds_the_handoff_to_the_requests_system_or_messages_never_the_summary_only_for_an_orchestrator_with_one() => AssertGroup("R5:", 3);

    // ---- P3-13 fix ----

    [Fact]
    public void R4_a_drive_read_that_keeps_failing_decides_the_cause_of_where_the_succession_stands_by_its_clock() => AssertGroup("R4 stall:", 3);

    [Fact]
    public void R4_the_wait_is_LEAN_WORKER_RELOAD_WAIT_SECONDS_5_to_600_else_600_and_the_seam_wins() => AssertGroup("R4 wait:", 2);

    [Fact]
    public void R3_the_successor_takes_the_predecessors_model_and_agent_from_its_newest_finished_step_else_the_session() => AssertGroup("R3 model:", 1);

    // ---- P3-13 review (M1-M4, m4, m5) ----

    [Fact]
    public void M1_once_the_successors_step_after_its_prompt_was_seen_a_failing_archive_decides_no_cause_and_is_retried() => AssertGroup("succession review M1:", 1);

    [Fact]
    public void M2_only_a_step_after_the_listed_succession_prompt_archives_and_a_failed_idle_before_the_prompt_is_no_failed_first_step() => AssertGroup("succession review M2:", 2);

    [Fact]
    public void M3a_no_handoff_needs_the_successor_read_to_answer_404_a_found_one_is_prompted_a_failing_one_decides_at_twice_the_wait() => AssertGroup("succession review M3 a:", 2);

    [Fact]
    public void M3b_reloadFailed_read_at_the_drive_before_the_create_or_before_the_prompt_unblocks_and_archives_a_successor_without_a_step_after_its_prompt() => AssertGroup("succession review M3 b:", 2);

    [Fact]
    public void M3b_a_failed_archive_of_the_abandoned_successor_is_logged_and_retried_on_each_drive_until_confirmed_and_the_predecessor_stays_unblocked() => AssertGroup("succession review abandon:", 1);

    [Fact]
    public void M4_a_session_read_as_a_non_orchestrator_loses_its_state_and_block_with_one_log_line() => AssertGroup("succession review M4:", 1);

    [Fact]
    public void Minor_m4_after_the_third_failed_create_a_successor_that_landed_is_read_and_prompted() => AssertGroup("succession review m4:", 1);

    [Fact]
    public void Minor_m5_the_hooks_write_and_end_start_successor_creates_clock_when_every_predecessor_read_fails() => AssertGroup("succession review m5:", 1);

    // ---- P3-13 fix 3 (M1', n1, n3, n5) ----

    [Fact]
    public void M1prime_once_one_instance_saw_the_successors_step_another_instance_or_a_reloaded_one_decides_no_successor_first_step() => AssertGroup("succession review M1' a:", 1);

    [Fact]
    public void M1prime_a_failed_drive_re_reads_the_successors_messages_a_step_decides_nothing_a_failing_read_decides_at_twice_the_wait() => AssertGroup("succession review M1' b:", 1);

    [Fact]
    public void N1_a_pending_sweep_is_driven_by_a_check_reading_reloadFailed_by_the_scan_despite_reloadFailed_and_by_the_drive_timer() => AssertGroup("succession review n1:", 3);

    [Fact]
    public void N3_after_this_instances_own_R4_the_sweep_is_retried_on_each_drive_until_a_404_a_confirmed_archive_or_a_step() => AssertGroup("succession review n3:", 3);

    [Fact]
    public void N5_once_the_successors_step_was_seen_a_drive_goes_straight_to_the_archive_with_no_message_read() => AssertGroup("succession review n5:", 1);

    // ---- P3-13 fix 4 (the decided R4 shared beside the sweep mark, adopted by every instance) ----

    [Fact]
    public void Edge_a_reloadFailed_write_failing_in_one_instance_unblocks_another_at_once_with_its_cause_and_time_and_a_failing_sweep_never_blocks_it() => AssertGroup("succession review edge:", 1);

    [Fact]
    public void R4_shared_an_instance_adopts_the_decided_cause_before_its_failing_read_of_the_predecessor_and_decides_none_of_its_own() => AssertGroup("R4 shared read:", 1);

    [Fact]
    public void R4_shared_an_instances_own_failing_reloadFailed_write_still_sweeps_the_successor_in_the_same_drive() => AssertGroup("R4 shared sweep:", 1);

    [Fact]
    public void R4_shared_a_check_adopts_the_decided_cause_and_never_puts_the_predecessor_at_its_line_again() => AssertGroup("R4 shared check:", 1);

    [Fact]
    public void R4_shared_a_fresh_instance_after_a_reload_adopts_the_decided_cause_in_its_check_and_its_tool_guard() => AssertGroup("R4 shared reload:", 1);

    [Fact]
    public void R4_shared_a_failing_sweep_never_blocks_the_instance_and_is_retried_until_it_settles() => AssertGroup("R4 shared failing sweep:", 1);

    [Fact]
    public void R4_shared_a_later_R4_keeps_the_cause_and_time_abandon_read_from_the_metadata() => AssertGroup("R4 shared abandon:", 1);

    [Fact]
    public void R4_shared_the_tool_guard_lets_the_next_tool_through_after_an_adopt_with_no_drive_in_between() => AssertGroup("R4 shared guard:", 1);

    // ---- reload pack R1 (#289, #290, #293, #294, #298, #299) ----

    [Fact]
    public void Issue_289_R5_adds_only_a_handoff_the_session_evidently_wrote_and_only_a_completed_hook_status_is_a_write() => AssertGroup("#289:", 5);

    [Fact]
    public void Issue_290_the_reloadFailed_marker_is_posted_before_the_unblock_and_read_alone_never_puts_the_session_at_its_line_or_starts_a_succession() => AssertGroup("#290:", 3);

    [Fact]
    public void Issue_293_an_inherited_track_run_or_owner_the_launcher_would_refuse_is_successor_create_and_named_in_no_prompt() => AssertGroup("#293:", 1);

    [Fact]
    public void Issue_294_a_successor_model_or_agent_that_is_no_valid_name_is_left_out_of_the_create_and_logged() => AssertGroup("#294:", 1);

    [Fact]
    public void Issue_298_a_handoff_in_the_v2_home_or_a_secrets_folder_or_behind_a_link_into_one_is_refused() => AssertGroup("#298:", 4);

    [Fact]
    public void Issue_299_a_concurrent_metadata_change_during_the_reloadFailed_write_is_merged_and_written_again_3_writes_at_most() => AssertGroup("#299:", 1);

    // ---- #491 slice 6: R9's arbitration (plugin 1.2.0; the r2b follow-ups 1.2.1) ----

    [Fact]
    public void R9_the_spawn_hold_runs_from_the_trigger_a_staged_boundary_holds_it_the_floor_refuses_below_60_s_a_held_fired_drive_parks_nothing_and_a_configured_hold_at_or_above_the_wait_is_refused_loudly() => AssertGroup("R9 hold:", 4);

    [Fact]
    public void R9_the_declaration_gate_spawns_only_on_a_first_level_Succession_continue_line_and_decides_no_park_otherwise() => AssertGroup("R9 gate:", 2);

    [Fact]
    public void R9_a_collapsed_listing_clears_the_life_exactly_a_late_steer_completion_marks_nothing_the_second_exhaustion_steers_under_the_regenerated_key_and_the_held_failure_and_shared_marks_are_pinned_directly() => AssertGroup("R9 revert:", 6);

    [Fact]
    public void R9_the_line_steer_is_salted_with_the_oldest_row_the_reloadFailed_marker_is_posted_salted_and_the_successors_prompt_stays_unsalted() => AssertGroup("R9 keys:", 1);

    // ---- reload pack R2 (#291, #292, #300, #301, #302, #303, #304, #305) ----

    [Fact]
    public void Issue_291_an_instance_stops_driving_and_its_timers_only_once_a_newer_instances_hook_fired_its_hooks_still_run_and_malformed_marks_are_replaced() => AssertGroup("#291:", 9);

    [Fact]
    public void Issue_292_no_handoffs_clock_starts_at_the_crossing_messages_time_created_and_a_reload_does_not_restart_it() => AssertGroup("#292:", 1);

    [Fact]
    public void Issue_300_the_sweeps_confirmed_archive_interrupts_the_successor_once_bounded_a_failure_only_logged() => AssertGroup("#300:", 2);

    [Fact]
    public void Issue_301_after_create_overdue_and_the_sweep_take_a_step_by_one_rule() => AssertGroup("#301:", 1);

    [Fact]
    public void Issue_302_after_a_server_restart_successor_first_step_waits_one_wait_after_the_first_failed_re_read_shared_by_every_instance() => AssertGroup("#302:", 1);

    [Fact]
    public void Issue_303_a_404_predecessor_or_twice_the_wait_settles_the_sweep_with_a_log_line_archiving_and_unblocking_nothing_new() => AssertGroup("#303:", 2);

    [Fact]
    public void Issue_304_a_session_at_its_line_anew_with_no_succession_under_way_gets_its_clocks_reset_else_they_are_kept() => AssertGroup("#304:", 1);

    [Fact]
    public void Issue_305_the_successor_is_read_before_the_straight_to_archive_an_archived_or_deleted_one_is_successor_create_a_failed_read_retried() => AssertGroup("#305:", 1);

    // ---- reload pack R3 (#278, #280, #281, #284, #328, #329, #330) ----

    [Fact]
    public void Issue_278_unclassified_sessions_steps_are_kept_apart_from_orchestrator_states_and_a_state_dropped_during_its_check_gets_the_result() => AssertGroup("#278:", 5);

    [Fact]
    public void Issue_280_the_context_line_window_is_the_divisor_only_when_the_server_lists_no_limit() => AssertGroup("#280:", 1);

    [Fact]
    public void Issue_281_the_check_reads_newest_first_to_the_newest_finished_step_and_falls_back_to_the_whole_read_when_out_of_order() => AssertGroup("#281:", 5);

    [Fact]
    public void Issue_284_a_session_read_block_is_lifted_on_a_first_call_and_a_plain_answer_is_other_only_for_a_session_not_known_as_an_orchestrator() => AssertGroup("#284:", 4);

    [Fact]
    public void Issue_328_the_tool_guard_waits_for_a_marker_post_and_a_marker_without_the_metadata_key_is_written() => AssertGroup("#328:", 3);

    [Fact]
    public void Issue_329_of_two_different_reloadFailed_writes_the_earlier_by_at_is_kept_and_both_are_logged() => AssertGroup("#329:", 8);

    [Fact]
    public void Issue_330_a_model_that_is_no_provider_model_name_is_named_in_no_steer() => AssertGroup("#330:", 1);

    [Fact]
    public void Every_runner_case_belongs_to_a_group_and_all_ran()
    {
        Assert.All(run.Results.Keys, k => Assert.Contains(_prefixes, p => k.StartsWith(p, StringComparison.Ordinal)));
        Assert.True(run.Results.Count >= 134, "only " + run.Results.Count.ToString(CultureInfo.InvariantCulture) + " reload cases ran");
    }
}
