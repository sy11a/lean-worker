using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Harness;

/// <summary>
/// Open item 6 (issue #186), a provider usage limit: the stub fails the model calls of one session (<c>FAIL_STATUS</c>,
/// <c>FAIL_BODY</c>, <c>FAIL_TIMES</c>, <c>RETRY_AFTER</c>) while <c>GET /api/event</c> is read, and the case pins the
/// events, the <c>run --format json</c> lines, the retries with their delays and the session's outcome of 2.4.2.
/// </summary>
public sealed class UsageLimitCases
{
    private static readonly TimeSpan _watch = TimeSpan.FromSeconds(45);

    private static readonly string?[] _quotaLines = ["step_start", "error"];

    /// <summary>
    /// One failure scenario on the stub model: z.ai's usage limit (a 429 with the 1308 body, every call), a 429 with the
    /// same code and another message once, a plain 429 twice without and with <c>Retry-After: 1</c>, once with
    /// <c>Retry-After: 20</c>, and with <c>Retry-After: 1</c> on every call (watched for 45 s, then interrupted).
    /// </summary>
    [Theory]
    [InlineData("usage-limit")]
    [InlineData("code-1308-only")]
    [InlineData("plain-429-twice")]
    [InlineData("retry-after-twice")]
    [InlineData("retry-after-long")]
    [InlineData("retry-after-always")]
    public async Task HX_M6_usage_limitAsync(string scenario)
    {
        ArgumentNullException.ThrowIfNull(scenario);
        CancellationToken cancel = TestContext.Current.CancellationToken;
        await using MeasureRig rig = new("HX_M6_usage_limit_" + scenario);
        OpencodeServer server = await rig.StartAsync(LoopbackPort.Free(), service: false, cancel);
        using OpencodeApi api = server.Api(rig.Home.Work);
        await using EventStream events = await EventStream.OpenAsync(server, cancel);
        string id = MeasureRig.NewId("ses_");
        _ = await rig.CreateSessionAsync(api, id, metadata: null, cancel);
        RunningClient client = rig.Run(server, id, Prompt(scenario));
        bool ended = await client.WaitAsync(_watch, cancel);
        await rig.NoteSessionAsync(api, id, "after " + (ended ? "the client ended" : "45 s"), cancel);
        string? activeBefore = await MeasureRig.ActiveAsync(api, id, cancel);
        string? outcomeBefore = await MeasureRig.OutcomeAsync(api, id, cancel);
        if (!ended)
        {
            OpencodeApi.Answer interrupt = await api.SendAsync(HttpMethod.Post, "/api/session/" + id + "/interrupt", body: null, cancel);
            rig.Note("interrupt: " + interrupt);
            Assert.True(await client.WaitAsync(TimeSpan.FromSeconds(10), cancel), "the client outlived the interrupt\n" + rig.Seen);
        }

        await events.WaitQuietAsync(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10), cancel);
        await rig.NoteSessionAsync(api, id, "end", cancel);
        rig.Note(client.Describe());
        Seen seen = new(Lines(client.Stdout), Own(events, id), client.ExitCode, await MeasureRig.OutcomeAsync(api, id, cancel), rig.AgentCalls);
        NoteEvents(rig, seen.Events);
        NoteCalls(rig);
        await rig.FinishAsync(cancel);

        if (scenario is "usage-limit")
        {
            AssertQuota(rig, seen, ended);
        }
        else if (scenario is "retry-after-always")
        {
            AssertEndless(rig, seen, ended, activeBefore, outcomeBefore);
        }
        else
        {
            AssertRetried(rig, seen, ended, scenario);
        }
    }

    private static string Prompt(string scenario)
    {
        return scenario switch
        {
            "usage-limit" => "FAIL_STATUS=429 FAIL_BODY=" + LimitCases.ZaiUsageLimitBody + " usage limit",
            "code-1308-only" => "FAIL_STATUS=429 FAIL_TIMES=1 FAIL_BODY={\"error\":{\"code\":\"1308\",\"message\":\"stub failure\"}} code only",
            "plain-429-twice" => "FAIL_STATUS=429 FAIL_TIMES=2 rate limited without header",
            "retry-after-twice" => "FAIL_STATUS=429 RETRY_AFTER=1 FAIL_TIMES=2 rate limited twice",
            "retry-after-long" => "FAIL_STATUS=429 RETRY_AFTER=20 FAIL_TIMES=1 rate limited long",
            _ => "FAIL_STATUS=429 RETRY_AFTER=1 rate limited always",
        };
    }

    /// <summary>
    /// The retries, the Retry-After it reports (ms; null when the field is absent) and the failure count per scenario
    /// that recovers.
    /// </summary>
    private static (int Retries, long? RetryAfterMs) Expected(string scenario)
    {
        return scenario switch
        {
            "code-1308-only" => (1, null),
            "plain-429-twice" => (2, null),
            "retry-after-twice" => (2, 1000),
            _ => (1, 20000),
        };
    }

    /// <summary>
    /// z.ai's usage limit: no retry. One model call, then <c>session.step.failed</c> and <c>session.execution.failed</c>
    /// with <c>error.type: "provider.quota"</c>, the provider's message and body; the client prints one <c>error</c>
    /// line and exits 1; the outcome is <c>failed</c>.
    /// </summary>
    private static void AssertQuota(MeasureRig rig, Seen seen, bool ended)
    {
        Assert.True(ended, "the usage-limit run did not end within 45 s\n" + rig.Seen);
        Assert.Equal(1, seen.ExitCode);
        Assert.Equal("failed", seen.Outcome);
        Assert.Equal(1, seen.AgentCalls);
        Assert.Equal(_quotaLines, seen.Lines.Select(l => MeasureRig.Text(l["type"])), StringComparer.Ordinal);
        JsonObject quota = new()
        {
            ["type"] = "provider.quota",
            ["message"] = "Usage limit reached for 5 hour. Your limit will reset at 2026-11-29 18:00:00",
            ["status"] = 429,
            ["response"] = new JsonObject { ["body"] = LimitCases.ZaiUsageLimitBody },
        };
        Assert.True(JsonNode.DeepEquals(quota, seen.Lines[^1]["error"]), "error line: " + seen.Lines[^1].ToJsonString());
        Assert.Empty(seen.Of("session.retry.scheduled"));
        Assert.True(JsonNode.DeepEquals(quota, Assert.Single(seen.Of("session.step.failed"))["data"]?["error"]), "session.step.failed\n" + rig.Seen);
        Assert.True(JsonNode.DeepEquals(quota, Assert.Single(seen.Of("session.execution.failed"))["data"]?["error"]), "session.execution.failed\n" + rig.Seen);
        Assert.Empty(seen.Of("session.execution.succeeded"));
    }

    /// <summary>
    /// A 429 that is not a usage limit (a plain one, or z.ai's code with another message) is a <c>provider.rate-limit</c>:
    /// each failed call gives a <c>retry</c> line and a <c>session.retry.scheduled</c> (attempt 2, 3, ...), the step is
    /// started again under the same assistant message, no step fails, and the session ends <c>succeeded</c>. The delay
    /// is a backoff of about 2 s, then 4 s; a longer Retry-After (20 s) is waited out instead.
    /// </summary>
    private static void AssertRetried(MeasureRig rig, Seen seen, bool ended, string scenario)
    {
        (int retries, long? retryAfterMs) = Expected(scenario);
        Assert.True(ended, scenario + " did not end within 45 s\n" + rig.Seen);
        Assert.Equal(0, seen.ExitCode);
        Assert.Equal("succeeded", seen.Outcome);
        Assert.Equal(retries + 1, seen.AgentCalls);
        JsonObject[] retryLines = [.. seen.Lines.Where(l => MeasureRig.Text(l["type"]) is "retry")];
        JsonObject[] scheduled = seen.Of("session.retry.scheduled");
        Assert.Equal(Enumerable.Range(2, retries), retryLines.Select(l => (int)Number(l["attempt"])));
        Assert.Equal(Enumerable.Range(2, retries), scheduled.Select(e => (int)Number(e["data"]?["attempt"])));
        Assert.DoesNotContain(seen.Lines, l => MeasureRig.Text(l["type"]) is "error");
        foreach (JsonNode? error in retryLines.Select(l => l["error"]).Concat(scheduled.Select(e => e["data"]?["error"])))
        {
            Assert.Equal("provider.rate-limit", MeasureRig.Text(error?["type"]));
            Assert.Equal(429, (int)Number(error?["status"]));
            Assert.Equal(retryAfterMs, error?["retryAfterMs"] is null ? null : Number(error["retryAfterMs"]));
        }

        double[] delays = [.. scheduled.Select(e => Delay(e))];
        rig.Note("retry delays (s): " + string.Join(", ", delays.Select(d => d.ToString("0.00", CultureInfo.InvariantCulture))));
        if (retryAfterMs is 20000)
        {
            Assert.InRange(delays[0], 19.5, 21);
        }
        else
        {
            AssertBackoff(delays);
        }

        Assert.Empty(seen.Of("session.step.failed"));
        Assert.Equal(retries + 1, seen.Of("session.step.started").Length);
        _ = Assert.Single(seen.Of("session.step.started").Select(e => MeasureRig.Text(e["data"]?["assistantMessageID"])).Distinct(StringComparer.Ordinal));
        _ = Assert.Single(seen.Of("session.execution.succeeded"));
    }

    /// <summary>
    /// A 429 on every call: the session retries without end (attempt 2, 3, ... after 45 s it is still <c>running</c>
    /// with no outcome); the delays grow and stop at about 10 s. An interrupt then ends it <c>interrupted</c> with
    /// <c>session.execution.interrupted</c> and no failed step, and the client prints an <c>aborted</c> error line.
    /// </summary>
    private static void AssertEndless(MeasureRig rig, Seen seen, bool ended, string? activeBefore, string? outcomeBefore)
    {
        Assert.False(ended, "the always-failing run ended within 45 s\n" + rig.Seen);
        Assert.Equal("running", activeBefore);
        Assert.Null(outcomeBefore);
        Assert.Equal("interrupted", seen.Outcome);
        Assert.Equal(1, seen.ExitCode);
        Assert.InRange(seen.AgentCalls, 5, 8);
        JsonObject[] scheduled = seen.Of("session.retry.scheduled");
        Assert.Equal(Enumerable.Range(2, scheduled.Length), scheduled.Select(e => (int)Number(e["data"]?["attempt"])));
        Assert.Equal(scheduled.Length, seen.Lines.Count(l => MeasureRig.Text(l["type"]) is "retry"));
        double[] delays = [.. scheduled.Select(e => Delay(e))];
        rig.Note("retry delays (s): " + string.Join(", ", delays.Select(d => d.ToString("0.00", CultureInfo.InvariantCulture))));
        AssertBackoff(delays);
        Assert.All(delays.Skip(2), d => Assert.InRange(d, 6, 14));
        Assert.Equal("aborted", MeasureRig.Text(seen.Lines[^1]["error"]?["type"]));
        Assert.Equal("user", MeasureRig.Text(Assert.Single(seen.Of("session.execution.interrupted"))["data"]?["reason"]));
        Assert.Empty(seen.Of("session.step.failed"));
        Assert.Empty(seen.Of("session.execution.failed"));
    }

    /// <summary>
    /// The backoff seen on 2.4.2 when Retry-After is absent or shorter: 1.6-2.3 s, then 3.5-4.8 s.
    /// </summary>
    private static void AssertBackoff(double[] delays)
    {
        Assert.InRange(delays[0], 1, 3.5);
        if (delays.Length <= 1)
        {
            return;
        }

        Assert.InRange(delays[1], 2.5, 7);
    }

    /// <summary>
    /// The seconds from a <c>session.retry.scheduled</c> event to the retry it schedules (<c>data.at</c> - <c>created</c>).
    /// </summary>
    private static double Delay(JsonObject e) => (Number(e["data"]?["at"]) - Number(e["created"])) / 1000.0;

    private static long Number(JsonNode? node) => node is JsonValue value && value.TryGetValue(out long number) ? number : throw new InvalidOperationException("not a number: " + node?.ToJsonString());

    private static List<JsonObject> Lines(string stdout)
        => [.. stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(text => ParseLine(text)).OfType<JsonObject>()];

    /// <summary>
    /// One run line as a JSON object; null when it is not one (the client's output is in the failure message).
    /// </summary>
    private static JsonObject? ParseLine(string text)
    {
        try
        {
            return JsonNode.Parse(text) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The events of the session <paramref name="id"/> (every event whose first <c>sessionID</c> is it).
    /// </summary>
    private static List<JsonObject> Own(EventStream events, string id) => [.. events.Events.Where(e => ContractCases.SessionIdOf(e) == id)];

    private static void NoteEvents(MeasureRig rig, List<JsonObject> events)
    {
        foreach (JsonObject e in events)
        {
            string? type = EventStream.TypeOf(e);
            rig.Note("event " + type + (type is "session.text.delta" or "session.step.streamed" ? string.Empty : " " + e.ToJsonString()));
        }
    }

    private static void NoteCalls(MeasureRig rig)
    {
        IReadOnlyList<string> bodies = rig.Stub.Bodies;
        IReadOnlyList<DateTimeOffset> arrivals = rig.Stub.Arrivals;
        for (int i = 0; i < bodies.Count; i++)
        {
            string kind = JsonNode.Parse(bodies[i])?["tools"] is JsonArray { Count: > 0 } ? "agent" : "side";
            rig.Note("stub call " + arrivals[i].ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) + " " + kind);
        }

        rig.Note("stub failures: " + rig.Stub.Failures.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// What one scenario saw: the client's run lines, the session's events, the client's exit code, the final outcome
    /// and the agent calls the stub got.
    /// </summary>
    private sealed record Seen(List<JsonObject> Lines, List<JsonObject> Events, int? ExitCode, string? Outcome, int AgentCalls)
    {
        public JsonObject[] Of(string type) => [.. Events.Where(e => EventStream.TypeOf(e) == type)];
    }
}
