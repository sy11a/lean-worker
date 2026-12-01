using System.Net;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// A string that does not decode (a lone surrogate escape, bytes that are not UTF-8), in a name or a value, at the top
/// or nested, in an otherwise good answer: <see cref="Opencode2Api"/>'s calls fail with exit 2 ("the answer is not
/// JSON"), never with another exception; <c>GET /api/info</c> takes the no-version path (exit 8).
/// </summary>
public sealed class StrictJsonCallerTests : IDisposable
{
    private const string Password = "pw-strict-caller-2e9d";
    private const string Unit = "lean-worker-opencode2.service";
    private const string WorkDir = "/work/repo";
    private const string NoVersion = "opencode 2 server at http://127.0.0.1:4296 gave no version on /api/info; check that lean-worker-opencode2.service runs opencode 2";

    private static readonly SessionMeta _meta = SessionMeta.ForWorker("repo/name", "20261130-120000-job", 1, "/work/repo/.lean-worker/runs/20261130-120000-job");

    private readonly FakeV2Server _server = new();
    private readonly Opencode2Api _api;

    public StrictJsonCallerTests() => _api = new(V2Connection.ForTest(new Uri(FakeV2Server.Url), Password, Unit, "2.4.2", _server));

    public void Dispose()
    {
        _api.Dispose();
        _server.Dispose();
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static string Id => _meta.SessionId();

    /// <summary>
    /// Where a bad string goes in front of a good answer's members: a name, a value, a nested name and value.
    /// </summary>
    private static readonly string[] _prefixes =
    [
        "{\"~\":0,",
        "{\"extra\":\"~\",",
        "{\"extra\":[{\"k\":{\"~\":\"~\"}}],",
    ];

    public static TheoryData<string, string, string> Cases()
    {
        TheoryData<string, string, string> data = [];
        foreach (string call in (string[])["create", "get", "list"])
        {
            foreach (string prefix in _prefixes)
            {
                foreach ((string name, _) in StrictJsonDecodeTests.BadContents)
                {
                    data.Add(call, prefix, name);
                }
            }
        }

        return data;
    }

    private static byte[] Bad(string template, string bad) =>
        StrictJsonDecodeTests.With(template, StrictJsonDecodeTests.BadContents.Single(b => b.Name == bad).Bytes);

    private static string GoodAnswer(string call)
    {
        JsonObject session = FakeV2Server.Session(Id, WorkDir, _meta.ToJson());
        return call is "list"
            ? new JsonObject { ["data"] = new JsonArray(session), ["cursor"] = new JsonObject() }.ToJsonString()
            : new JsonObject { ["data"] = session }.ToJsonString();
    }

    private async Task<object?> CallAsync(string call)
    {
        return call switch
        {
            "create" => await _api.CreateSessionAsync(Id, _meta, WorkDir, Token),
            "get" => await _api.GetSessionAsync(Id, Token),
            _ => await _api.ListSessionsAsync(cursor: null, Token),
        };
    }

    private void AnswerAll(byte[] body) =>
        _server.Before = (_, _) => Task.FromResult<HttpResponseMessage?>(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) });

    [Theory]
    [InlineData("create")]
    [InlineData("get")]
    [InlineData("list")]
    public async Task The_good_answer_without_the_bad_string_is_readAsync(string call)
    {
        AnswerAll(System.Text.Encoding.UTF8.GetBytes(GoodAnswer(call)));

        Assert.NotNull(await CallAsync(call));
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task A_string_that_does_not_decode_is_exit_2_for_every_callAsync(string call, string prefix, string bad)
    {
        AnswerAll(Bad(prefix + GoodAnswer(call)[1..], bad));

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await CallAsync(call));

        Assert.StartsWith("the opencode 2 server's answer to ", ex.Message, StringComparison.Ordinal);
        Assert.EndsWith("the answer is not JSON (or has a duplicate key)", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(Password, ex.ToString(), StringComparison.Ordinal);
    }

    // ---- GET /api/info ----

    public static TheoryData<string, string> InfoCases()
    {
        TheoryData<string, string> data = [];
        foreach (string template in (string[])["{\"version\":\"~\"}", "{\"~\":1,\"version\":\"2.4.2\"}", "{\"version\":\"2.4.2\",\"build\":\"~\"}", "{\"version\":\"2.4.2\",\"x\":[{\"~\":{\"y\":\"~\"}}]}"])
        {
            foreach ((string name, _) in StrictJsonDecodeTests.BadContents)
            {
                data.Add(template, name);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(InfoCases))]
    public async Task A_string_that_does_not_decode_in_api_info_takes_the_no_version_pathAsync(string template, string bad)
    {
        using FakeV2Server info = new() { Before = (_, _) => Task.FromResult<HttpResponseMessage?>(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Bad(template, bad)) }) };

        LaunchRefusedException ex = await Assert.ThrowsAsync<LaunchRefusedException>(async () =>
            await new ServerProbe(info).VersionAsync(new Uri(FakeV2Server.Url), Password, Unit, Token));

        Assert.Equal(LaunchRefused.ServerDown, ex.ExitCode);
        Assert.Equal(NoVersion, ex.Message);
        Assert.Equal("the answer is not a JSON object with a non-empty string \"version\"", ex.Detail);
    }
}
