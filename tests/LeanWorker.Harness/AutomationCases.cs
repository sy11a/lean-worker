using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Harness;

/// <summary>
/// #466 (spec V3): the shipped v2 posture disables 2.4.2's automations — <c>"automations": false</c> in the global
/// config, the fourth off key, written by <c>opencode2 install</c> and required by the V3 check. The issue's key-name
/// claim is measured here against the real 2.4.2 server (the fetched binary): the pinned openapi's automation routes
/// say "Set automations to false in the directory's config to disable access" and its config schema holds
/// <c>automations</c> as a boolean, and this case pins what the create route then answers, in both postures, for the
/// same attempt — a recurring <c>shell</c> action (prompt, code and shell are 2.4.2's automation actions; the shell
/// one runs without a model) with the trigger an hour away and everything inside the case's temp world.
/// Measured 2026-12-21 (HX-A-automations-off): with the key the create is refused
/// <c>403 {"_tag":"ForbiddenError","message":"Automations are disabled. Set automations to true in config to enable them."}</c>
/// (the list route stays alive and empty, <c>200 {"data":[]}</c>); without the key (the control: the same home with the
/// config rewritten without it — the old posture, automations default-on — and the server restarted) the same create
/// goes through, <c>200 {"data":{id,...}}</c>, and the case deletes the automation at once, an hour before its trigger.
/// The server runs without the pinned guard (<see cref="V2LaunchRig.ListNoPlugin"/>): the guard refuses an automation
/// create from a session it cannot read (the launcher's sessions carry metadata, a raw API session does not), which
/// would mask the switch this case measures. The gate is the key: if 2.4.2 ever answers the two postures identically
/// again (an upgrade that dropped the switch, the key renamed), the case fails loudly naming both answers — the fix
/// then needs the real mechanism from the openapi's config schema, never a pinned no-op key.
/// </summary>
[Collection(LauncherInProcessDefinition.Name)]
[UnsupportedOSPlatform("windows")]
public sealed class AutomationCases : IAsyncDisposable
{
    private readonly V2LaunchRig _rig = new();

    public async ValueTask DisposeAsync()
    {
        await _rig.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    private static string Show(OpencodeApi.Answer answer) =>
        answer.Status.ToString(System.Globalization.CultureInfo.InvariantCulture) + " " + answer.Body;

    /// <summary>
    /// The create attempt both postures answer: a shell automation of the case's directory, tied to a local session
    /// (2.4.2: a shell action needs one — measured, see the case below), its trigger an hour away.
    /// </summary>
    private JsonObject CreatePayload(string sessionId)
    {
        return new JsonObject
        {
            ["name"] = "hx-automation-probe",
            ["sessionID"] = sessionId,
            ["directory"] = _rig.Home.Work,
            ["trigger"] = new JsonObject { ["type"] = "every", ["every"] = "1 hour" },
            ["action"] = new JsonObject { ["type"] = "shell", ["command"] = "echo hx-automation-probe" },
        };
    }

    /// <summary>
    /// HX-A-automations-off (#466): with <c>"automations": false</c> the automation-create attempt is refused (403,
    /// "Automations are disabled"), without it the same attempt creates an automation (and the case deletes it before
    /// its trigger). The measured answers of both directions are pinned below.
    /// </summary>
    [Fact]
    public async Task HX_A_automations_off_2_4_2Async()
    {
        // The shipped posture: the V3 config (automations:false, WriteV3Config) in place before the server starts.
        // The case measures 2.4.2's own automations switch, so the server runs without the pinned guard: the guard
        // refuses an automation create from a session it cannot read (measured, see below) and would mask the switch.
        _rig.ListNoPlugin();
        OpencodeServer server = await _rig.StartPassingServerAsync();
        Assert.Contains("\"automations\":false", await File.ReadAllTextAsync(_rig.Home.ConfigFile, V2LaunchRig.Cancel), StringComparison.Ordinal);
        using OpencodeApi api = server.Api(directory: _rig.Home.Work);

        // The session the shell action needs (sessions are not automations-gated; the control phase reuses it).
        OpencodeApi.Answer session = await api.SendAsync(HttpMethod.Post, "/api/session",
            new JsonObject { ["location"] = new JsonObject { ["directory"] = _rig.Home.Work } }, V2LaunchRig.Cancel);
        string? sessionId = session.Json?["data"]?["id"]?.GetValue<string>();
        Assert.True(session.Status is 200 && sessionId is not null, "the session create did not go through: " + Show(session));

        OpencodeApi.Answer createOff = await api.SendAsync(HttpMethod.Post, "/api/experimental/automation", CreatePayload(sessionId), V2LaunchRig.Cancel);
        OpencodeApi.Answer listOff = await api.SendAsync(HttpMethod.Get, "/api/experimental/automation", body: null, V2LaunchRig.Cancel);

        // The control: the old posture — the config rewritten without the key (a v2 home written before #466) — and
        // the server restarted, so it re-reads the config and runs automations default-on.
        JsonObject control = JsonNode.Parse(await File.ReadAllTextAsync(_rig.Home.ConfigFile, V2LaunchRig.Cancel))!.AsObject();
        Assert.True(control.Remove("automations"), "the V3 config held no automations key");
        await File.WriteAllTextAsync(_rig.Home.ConfigFile, control.ToJsonString() + "\n", V2LaunchRig.Cancel);
        OpencodeServer restarted = await _rig.RestartServerAsync();
        using OpencodeApi on = restarted.Api(directory: _rig.Home.Work);
        OpencodeApi.Answer listOn = await on.SendAsync(HttpMethod.Get, "/api/experimental/automation", body: null, V2LaunchRig.Cancel);
        OpencodeApi.Answer createOn = await on.SendAsync(HttpMethod.Post, "/api/experimental/automation", CreatePayload(sessionId), V2LaunchRig.Cancel);

        // No timer is left behind: the control's automation is deleted at once, an hour before its trigger.
        string? createdId = createOn.Json?["data"]?["id"]?.GetValue<string>();
        OpencodeApi.Answer deleteOn = createdId is null
            ? new OpencodeApi.Answer(0, "no automation created")
            : await on.SendAsync(HttpMethod.Delete, "/api/experimental/automation/" + Uri.EscapeDataString(createdId), body: null, V2LaunchRig.Cancel);

        string answers = "WITH automations:false  POST /api/experimental/automation " + Show(createOff)
            + "\nWITH automations:false  GET  /api/experimental/automation " + Show(listOff)
            + "\nCONTROL (no key)       GET  /api/experimental/automation " + Show(listOn)
            + "\nCONTROL (no key)       POST /api/experimental/automation " + Show(createOn)
            + "\nCONTROL (no key)       DELETE /api/experimental/automation/<id> " + Show(deleteOn);
        GuardRun.Note(nameof(HX_A_automations_off_2_4_2Async), answers);

        try
        {
            AssertMeasuredPostures(createOn, deleteOn, createdId, createOff, listOff, answers);
        }
        finally
        {
            // Airtight cleanup: if any assert above red while the control's automation is alive and its delete did
            // not go through, delete it again (best effort — its answer is the assert's business, not the finally's).
            if (createdId is not null && deleteOn.Status is not (>= 200 and < 300))
            {
                _ = await on.SendAsync(HttpMethod.Delete, "/api/experimental/automation/" + Uri.EscapeDataString(createdId), body: null, V2LaunchRig.Cancel);
            }
        }
    }

    // The measured answers' assertions, split from the case body (the length and complexity gates): the control
    // first (the route alive, the payload valid), then the shipped posture's refusal.
    private static void AssertMeasuredPostures(OpencodeApi.Answer createOn, OpencodeApi.Answer deleteOn, string? createdId,
        OpencodeApi.Answer createOff, OpencodeApi.Answer listOff, string answers)
    {
        // The control proves the route is alive and the payload valid: the same create answers 2xx with the
        // automation and the delete removes it again.
        Assert.True(createOn.Status is >= 200 and < 300 && createdId is not null, "the control's create did not go through; " + answers);
        Assert.True(deleteOn.Status is >= 200 and < 300, "the control's delete did not go through; " + answers);

        // The shipped posture refuses the same attempt. A 2xx here would mean "automations" does not gate the routes
        // in this build: the key name is wrong and the fix needs the real mechanism — fail loudly with both answers,
        // never pin a no-op key. Pinned by status + _tag (the measured 403 body's human phrase — "Automations are
        // disabled. Set automations to true in config to enable them." — rides in the Note above, not an assert:
        // a wording change on a future re-pin must not false-alarm the gate).
        Assert.True(createOff.Status is 403,
            "2.4.2 did not refuse the automation create WITH automations:false — the key does not disable the routes; "
            + answers + " ; the key name is wrong for this build (#466): check the openapi's config schema for the real mechanism");
        Assert.True(createOff.Json?["_tag"]?.GetValue<string>() is "ForbiddenError",
            "the 403 is not the config-disabled ForbiddenError; " + answers);
        Assert.True(listOff.Status is 200 && listOff.Json?["data"] is JsonArray { Count: 0 },
            "the automation list WITH automations:false is not an alive empty list (measured 200 {\"data\":[]}); " + answers);
    }
}
