using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// P3-05 (spec P5, plan G16; reviews M6, its leftover, m10): <see cref="Refusals"/> reads every refusal path, a floor or
/// belt deny (<c>session.tool.failed</c> <c>permission.rejected</c>), an ask the run client rejected
/// (<c>permission.asked</c> then <c>permission.replied</c> <c>reject</c>) and the guard's throw (<c>unknown</c> with its
/// prefix), and counts each refusal once, on its tool call's failure, in every order of the ask, its reply and the
/// failure, joined by call id and without one; a rejected ask no failure joined counts once when settled; the counted
/// keys are never dropped; the items are bounded and escaped.
/// </summary>
public sealed class RefusalsTests
{
    private const string Shell = "shell";

    private static JsonObject Called(string id, string name, string command) =>
        new() { ["id"] = id, ["name"] = name, ["input"] = new JsonObject { ["command"] = command } };

    private static void Call(Refusals r, string id, string name = "bash", string command = "rm -rf x")
    {
        r.OnEvent("session.tool.input.started", new JsonObject { ["id"] = id, ["name"] = name });
        r.OnEvent("session.tool.called", Called(id, name, command));
    }

    private static void Failed(Refusals r, string id, string type = "permission.rejected", string? message = null)
    {
        JsonObject error = new() { ["type"] = type };
        if (message is not null)
        {
            error["message"] = message;
        }

        r.OnEvent("session.tool.failed", new JsonObject { ["id"] = id, ["error"] = error });
    }

    private static void Asked(Refusals r, string request, string? callId, string action = Shell, string resource = "WRAPPED")
    {
        JsonObject ask = new() { ["id"] = request, ["action"] = action, ["resources"] = new JsonArray(resource) };
        if (callId is not null)
        {
            ask["source"] = new JsonObject { ["id"] = callId };
        }

        r.OnEvent("permission.asked", ask);
    }

    private static void Replied(Refusals r, string request, string reply = "reject") =>
        r.OnEvent("permission.replied", new JsonObject { ["requestID"] = request, ["reply"] = reply });

    private static (string Action, string[] Resources, int Count) Item(JsonNode? node)
    {
        JsonObject o = node!.AsObject();
        return (o["action"]!.GetValue<string>(), [.. o["resources"]!.AsArray().Select(n => n!.GetValue<string>())], o["count"]!.GetValue<int>());
    }

    private static void AssertItem(JsonNode? node, string action, string resource, int count)
    {
        (string a, string[] resources, int c) = Item(node);
        Assert.Equal(action, a);
        Assert.Equal([resource], resources);
        Assert.Equal(count, c);
    }

    // ---- each path ----

    [Fact]
    public void A_deny_is_one_refusal_itemised_by_the_tool_name_and_its_command()
    {
        Refusals r = new();
        Call(r, "c1", "bash", "rm -rf x");

        Failed(r, "c1");

        Assert.Equal(1, r.Counted);
        Assert.Equal(1, r.Total);
        (string action, string[] resources, int count) = Item(Assert.Single(r.ToJson()));
        Assert.Equal("bash", action);
        Assert.Equal(["rm -rf x"], resources);
        Assert.Equal(1, count);
        Assert.Equal(["bash rm -rf x"], r.Lines());
    }

    [Fact]
    public void An_ask_the_client_rejected_then_its_call_failing_is_one_refusal_itemised_by_the_ask()
    {
        Refusals r = new();
        Call(r, "c1");
        Asked(r, "per_1", "c1", Shell, "<prefix> 'rm -rf x'");
        Replied(r, "per_1");

        Failed(r, "c1", "unknown", "the user rejected permission");

        Assert.Equal(1, r.Total);
        AssertItem(Assert.Single(r.ToJson()), Shell, "<prefix> 'rm -rf x'", 1);
    }

    [Fact]
    public void The_guards_throw_is_one_refusal()
    {
        Refusals r = new();
        Call(r, "c1", "edit", "x");

        Failed(r, "c1", "unknown", Refusals.GuardPrefix + "a write outside the worktree");

        Assert.Equal(1, r.Total);
        Assert.Equal("lean-worker-guard: ", Refusals.GuardPrefix);
    }

    [Theory]
    [InlineData("unknown", "lean-worker-guardx")]
    [InlineData("unknown", "something else lean-worker-guard: x")]
    [InlineData("unknown", null)]
    [InlineData("aborted", "lean-worker-guard: x")]
    [InlineData("execution", null)]
    public void Any_other_failure_without_an_ask_is_no_refusal(string type, string? message)
    {
        Refusals r = new();
        Call(r, "c1");

        Failed(r, "c1", type, message);

        Assert.Equal(0, r.Total);
        Assert.Empty(r.ToJson());
        Assert.Empty(r.Lines());
    }

    [Theory]
    [InlineData("once")]
    [InlineData("always")]
    public void An_ask_answered_otherwise_than_reject_is_no_refusal(string reply)
    {
        Refusals r = new();
        Call(r, "c1");
        Asked(r, "per_1", "c1");

        Replied(r, "per_1", reply);

        Assert.Equal(0, r.Total);
    }

    [Fact]
    public void A_rejected_ask_whose_call_never_fails_counts_once_when_settled_not_while_the_run_goes_on()
    {
        Refusals r = new();
        Call(r, "c1");
        Asked(r, "per_1", "c1");
        Replied(r, "per_1");

        Assert.Equal(0, r.Counted);
        Assert.Equal(1, r.Total);
        Assert.Equal(1, r.Total);
        Assert.Equal(1, r.Counted);
        _ = Assert.Single(r.ToJson());
    }

    [Fact]
    public void A_reply_to_an_ask_never_seen_counts_once_as_a_permission()
    {
        Refusals r = new();

        Replied(r, "per_lost");

        Assert.Equal(1, r.Total);
        Assert.Equal("permission", Item(Assert.Single(r.ToJson())).Action);
    }

    // ---- one count per refusal in every order (M6 and its leftover) ----

    public static TheoryData<string, bool> Orders()
    {
        TheoryData<string, bool> data = [];
        foreach (string order in (string[])["ask reply fail", "ask fail reply", "fail ask reply"])
        {
            data.Add(order, p2: true);
            data.Add(order, p2: false);
        }

        return data;
    }

    /// <summary>
    /// The ask, its reject and the call's failure in each order the stream can give them, the ask naming the call by
    /// <c>source.id</c> or naming none: one refusal, settled or not.
    /// </summary>
    [Theory]
    [MemberData(nameof(Orders))]
    public void One_refusal_counts_once_in_every_order_with_or_without_a_call_id(string order, bool withCallId)
    {
        Refusals r = new();
        Call(r, "c1");
        foreach (string step in order.Split(' '))
        {
            switch (step)
            {
                case "ask":
                    {
                        Asked(r, "per_1", withCallId ? "c1" : null);
                        break;
                    }

                case "reply":
                    {
                        Replied(r, "per_1");
                        break;
                    }

                default:
                    {
                        Failed(r, "c1");
                        break;
                    }
            }
        }

        Assert.Equal(1, r.Total);
        Assert.Equal(1, r.ToJson().Sum(i => i!["count"]!.GetValue<int>()));
        Assert.Equal(1, r.Total);
    }

    [Fact]
    public void An_ask_naming_an_unknown_source_is_joined_like_one_naming_none()
    {
        Refusals r = new();
        Call(r, "c1");
        Failed(r, "c1");

        Asked(r, "per_1", "msg_not_a_call");
        Replied(r, "per_1");

        Assert.Equal(1, r.Total);
    }

    [Fact]
    public void Two_refusals_with_asks_naming_no_call_count_twice_each_joined_to_its_own_failure()
    {
        Refusals r = new();
        Call(r, "c1", "bash", "one");
        Call(r, "c2", "bash", "two");
        Asked(r, "per_1", callId: null, Shell, "ONE");
        Replied(r, "per_1");
        Failed(r, "c1");
        Asked(r, "per_2", callId: null, Shell, "TWO");
        Replied(r, "per_2");
        Failed(r, "c2");

        Assert.Equal(2, r.Total);
        Assert.Equal([(Shell, "ONE"), (Shell, "TWO")], r.ToJson().Select(i => Item(i)).Select(i => (i.Action, i.Resources.Single())));
    }

    [Fact]
    public void The_same_call_failing_twice_counts_once()
    {
        Refusals r = new();
        Call(r, "c1");

        Failed(r, "c1");
        Failed(r, "c1");
        Failed(r, "c1", "unknown", Refusals.GuardPrefix + "again");

        Assert.Equal(1, r.Total);
    }

    [Fact]
    public void The_same_refusal_on_two_calls_is_one_item_counted_twice()
    {
        Refusals r = new();
        Call(r, "c1");
        Call(r, "c2");

        Failed(r, "c1");
        Failed(r, "c2");

        AssertItem(Assert.Single(r.ToJson()), "bash", "rm -rf x", 2);
        Assert.Equal(["bash rm -rf x (x2)"], r.Lines());
    }

    // ---- no clearing (m10) and the bounds ----

    [Fact]
    public void A_counted_call_is_never_counted_again_however_many_calls_follow()
    {
        Refusals r = new();
        Call(r, "c0");
        Failed(r, "c0");
        for (int i = 1; i <= 10_050; i++)
        {
            string id = "c" + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
            Call(r, id);
            Failed(r, id);
        }

        Failed(r, "c0");
        Asked(r, "per_x", "c0");
        Replied(r, "per_x");

        Assert.Equal(10_051, r.Total);
    }

    [Fact]
    public void Beyond_the_item_bound_refusals_only_count_and_the_lines_say_how_many_more()
    {
        Refusals r = new();
        for (int i = 0; i < Refusals.MaxItems + 3; i++)
        {
            string id = "c" + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
            Call(r, id, "bash", "cmd " + id);
            Failed(r, id);
        }

        Assert.Equal(Refusals.MaxItems + 3, r.Total);
        Assert.Equal(Refusals.MaxItems, r.ToJson().Count);
        Assert.Equal("... and 3 more (not itemised)", r.Lines()[^1]);
    }

    [Fact]
    public void Text_from_the_server_is_escaped_one_line_and_cut()
    {
        Refusals r = new();
        Call(r, "c1", "ba\u001b[2Jsh", "echo a\nb" + new string('x', 400));

        Failed(r, "c1");

        (string action, string[] resources, _) = Item(Assert.Single(r.ToJson()));
        Assert.DoesNotContain('\u001b', action);
        Assert.DoesNotContain('\n', resources[0]);
        Assert.Equal(Refusals.MaxText + 3, resources[0].Length);
        Assert.EndsWith("...", resources[0], StringComparison.Ordinal);
    }

    [Fact]
    public void A_file_tools_refusal_is_itemised_by_its_path()
    {
        Refusals r = new();
        r.OnEvent("session.tool.input.started", new JsonObject { ["id"] = "c1", ["name"] = "edit" });
        r.OnEvent("session.tool.called", new JsonObject { ["id"] = "c1", ["input"] = new JsonObject { ["filePath"] = "/home/u/.config/systemd/user/x.service", ["oldString"] = "a" } });

        Failed(r, "c1");

        AssertItem(Assert.Single(r.ToJson()), "edit", "/home/u/.config/systemd/user/x.service", 1);
    }

    [Fact]
    public void Events_of_other_types_and_shapes_are_ignored()
    {
        Refusals r = new();
        r.OnEvent("session.tool.failed", new JsonObject { ["error"] = new JsonObject { ["type"] = "permission.rejected" } });
        r.OnEvent("permission.replied", new JsonObject { ["reply"] = "reject" });
        r.OnEvent("session.step.ended", new JsonObject { ["id"] = "c1" });

        Assert.Equal(0, r.Total);
    }

    // ---- #251: a tool the cap's permissions lock removed ----

    private const string NoBash = "No tool named \"bash\" is currently available. Available tools: write.";

    [Fact]
    public void Before_the_lock_a_no_tool_named_failure_is_no_refusal()
    {
        Refusals r = new();
        Call(r, "c1", "bash", "ls");

        Failed(r, "c1", Refusals.MissingToolType, NoBash);

        Assert.Equal(0, r.Total);
        Assert.Empty(r.ToJson());
        Assert.Empty(r.Lines());
    }

    [Fact]
    public void After_the_lock_a_no_tool_named_failure_is_a_refusal_of_that_tool_with_the_calls_input_as_resources()
    {
        Refusals r = new();
        Call(r, "c0", "bash", "before");
        Failed(r, "c0", Refusals.MissingToolType, NoBash);

        r.LockActive();
        Call(r, "c1", "bash", "ls -la");
        Failed(r, "c1", Refusals.MissingToolType, NoBash);

        Assert.Equal(1, r.Total);
        AssertItem(Assert.Single(r.ToJson()), "bash", "ls -la", 1);
        Assert.Equal(["bash ls -la"], r.Lines());
        Assert.Equal("tool.execution", Refusals.MissingToolType);
        Assert.Equal("No tool named ", Refusals.MissingToolPrefix);
    }

    [Fact]
    public void After_the_lock_the_refusal_names_the_tool_the_message_names()
    {
        Refusals r = new();
        r.LockActive();
        Call(r, "c1", "webfetch", "https://x");

        Failed(r, "c1", Refusals.MissingToolType, "No tool named websearch here");

        AssertItem(Assert.Single(r.ToJson()), "websearch", "https://x", 1);
    }

    [Fact]
    public void After_the_lock_the_same_call_failing_twice_counts_once()
    {
        Refusals r = new();
        r.LockActive();
        Call(r, "c1", "bash", "ls");

        Failed(r, "c1", Refusals.MissingToolType, NoBash);
        Failed(r, "c1", Refusals.MissingToolType, NoBash);

        Assert.Equal(1, r.Total);
    }

    [Theory]
    [InlineData("unknown", NoBash)]
    [InlineData("execution", NoBash)]
    [InlineData("tool.execution", "no tool named \"bash\"")]
    [InlineData("tool.execution", "Error: No tool named \"bash\"")]
    [InlineData("tool.execution", "the command failed")]
    [InlineData("tool.execution", null)]
    public void After_the_lock_any_other_failure_is_still_no_refusal(string type, string? message)
    {
        Refusals r = new();
        r.LockActive();
        Call(r, "c1", "bash", "ls");

        Failed(r, "c1", type, message);

        Assert.Equal(0, r.Total);
    }

    [Theory]
    [InlineData("No tool named \"bash\" is currently available", "bash")]
    [InlineData("No tool named \"a b\"", "a b")]
    [InlineData("No tool named bash is currently available", "bash")]
    [InlineData("No tool named bash", "bash")]
    [InlineData("No tool named \"bash", null)]
    [InlineData("No tool named \"\" x", null)]
    [InlineData("No tool named ", null)]
    [InlineData("No tool named  bash", null)]
    [InlineData("no tool named bash", null)]
    public void MissingToolName_reads_the_quoted_or_bare_name(string message, string? name) =>
        Assert.Equal(name, Refusals.MissingToolName(message));

    // ---- minor 3 (#251): a missing-tool failure never joins the asks ----

    private static (string Action, string Resource, int Count)[] Items(Refusals r) =>
        [.. r.ToJson().Select(i => Item(i)).Select(i => (i.Action, i.Resources.Single(), i.Count)).OrderBy(i => i.Action, StringComparer.Ordinal)];

    [Fact]
    public void After_the_lock_a_missing_tool_failure_leaves_an_older_rejected_ask_naming_no_call_alone()
    {
        Refusals r = new();
        Call(r, "c1", "bash", "one");
        Asked(r, "per_1", callId: null, Shell, "ONE");
        Replied(r, "per_1");

        r.LockActive();
        Call(r, "c2", "bash", "ls");
        Failed(r, "c2", Refusals.MissingToolType, NoBash);

        Assert.Equal(2, r.Total);
        Assert.Equal([("bash", "ls", 1), (Shell, "ONE", 1)], Items(r));
    }

    [Fact]
    public void After_the_lock_a_missing_tool_failure_leaves_an_older_rejected_ask_to_its_own_failure()
    {
        Refusals r = new();
        Call(r, "c1", "bash", "one");
        Asked(r, "per_1", callId: null, Shell, "ONE");
        Replied(r, "per_1");

        r.LockActive();
        Call(r, "c2", "bash", "ls");
        Failed(r, "c2", Refusals.MissingToolType, NoBash);
        Failed(r, "c1");

        Assert.Equal(2, r.Total);
        Assert.Equal([("bash", "ls", 1), (Shell, "ONE", 1)], Items(r));
    }

    [Fact]
    public void After_the_lock_a_later_rejected_ask_naming_no_call_still_counts_after_a_missing_tool_failure()
    {
        Refusals r = new();
        r.LockActive();
        Call(r, "c1", "bash", "ls");
        Failed(r, "c1", Refusals.MissingToolType, NoBash);

        Asked(r, "per_2", callId: null, Shell, "TWO");
        Replied(r, "per_2");

        Assert.Equal(2, r.Total);
        Assert.Equal([("bash", "ls", 1), (Shell, "TWO", 1)], Items(r));
    }

    [Fact]
    public void After_the_lock_a_no_tool_named_failure_without_a_readable_name_falls_back_to_the_calls_tool()
    {
        Refusals r = new();
        r.LockActive();
        Call(r, "c1", "bash", "ls");

        Failed(r, "c1", Refusals.MissingToolType, "No tool named \"bash");

        AssertItem(Assert.Single(r.ToJson()), "bash", "ls", 1);
    }
}
