using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;
using Xunit.Sdk;

namespace LeanWorker.Harness;

/// <summary>
/// Tests of the harness's own parts (spec H1, H2): the guard, the start info, the stub model, the marker parser and
/// the real-home sentinels. None of them starts an opencode binary; the stub model is reached over real loopback HTTP.
/// </summary>
public sealed class HarnessSelfTests : IDisposable
{
    internal const string NothingStarted = "nothing is started";

    private static readonly TimeSpan _bound = TimeSpan.FromSeconds(30);

    private readonly string _base = Directory.CreateTempSubdirectory("lw-self-").FullName;

    /// <summary>
    /// Every variable the guard checks, one theory row each.
    /// </summary>
    public static TheoryData<string> Variables => [.. HarnessHome.IsolatedVariables];

    /// <summary>
    /// Deletes the fake homes of the test.
    /// </summary>
    public void Dispose() => Directory.Delete(_base, recursive: true);

    // ---- HarnessHome.Guard ----

    /// <summary>
    /// The environment <see cref="HarnessHome.Create"/> builds passes its own guard, with the real home and with a fake one.
    /// </summary>
    [Fact]
    public void Guard_passes_for_the_environment_Create_builds()
    {
        using HarnessHome home = HarnessHome.Create();

        HarnessHome.Guard(home.Environment, home.Root, home.RealHome);
        HarnessHome.Guard(home.Environment, home.Root, FakeRealHome());

        foreach (string name in HarnessHome.IsolatedVariables)
        {
            Assert.StartsWith(home.Root + Path.DirectorySeparatorChar, home.Environment[name], StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// A variable that is missing fails the guard.
    /// </summary>
    [Theory]
    [MemberData(nameof(Variables))]
    public void Guard_throws_when_a_variable_is_missing(string name)
    {
        string root = Root();
        Dictionary<string, string> env = Environment(root);
        _ = env.Remove(name);

        AssertRefused(env, root, FakeRealHome(), name);
    }

    /// <summary>
    /// A relative variable fails the guard.
    /// </summary>
    [Theory]
    [MemberData(nameof(Variables))]
    public void Guard_throws_when_a_variable_is_relative(string name)
    {
        string root = Root();
        Dictionary<string, string> env = Environment(root);
        env[name] = "home/.local";

        AssertRefused(env, root, FakeRealHome(), name);
    }

    /// <summary>
    /// A variable outside the root fails the guard (the real home itself, and an unrelated directory).
    /// </summary>
    [Theory]
    [MemberData(nameof(Variables))]
    public void Guard_throws_when_a_variable_is_outside_the_root(string name)
    {
        string root = Root();
        string realHome = FakeRealHome();
        Dictionary<string, string> env = Environment(root);

        env[name] = realHome;
        AssertRefused(env, root, realHome, name);

        env[name] = Path.Combine(_base, "elsewhere");
        AssertRefused(env, root, realHome, name);
    }

    /// <summary>
    /// A sibling whose name has the root as a string prefix is not under the root.
    /// </summary>
    [Theory]
    [MemberData(nameof(Variables))]
    public void Guard_throws_when_a_variable_is_a_sibling_with_the_root_as_prefix(string name)
    {
        string root = Root();
        Dictionary<string, string> env = Environment(root);
        env[name] = Path.Combine(root + "b", "home");

        AssertRefused(env, root, FakeRealHome(), name);
    }

    /// <summary>
    /// A path with <c>..</c> that leaves the root fails; one that stays inside passes.
    /// </summary>
    [Theory]
    [MemberData(nameof(Variables))]
    public void Guard_resolves_dot_dot_before_checking_the_root(string name)
    {
        string root = Root();
        string realHome = FakeRealHome();
        Dictionary<string, string> env = Environment(root);

        env[name] = Path.Combine(root, "home", "..", "..", "outside");
        AssertRefused(env, root, realHome, name);

        env[name] = Path.Combine(root, "home", "..", "..", Path.GetFileName(root) + "b");
        AssertRefused(env, root, realHome, name);

        env[name] = Path.Combine(root, "home", "..", "home", "inside");
        HarnessHome.Guard(env, root, realHome);
    }

    /// <summary>
    /// A relative root, or a relative real home, fails the guard.
    /// </summary>
    [Fact]
    public void Guard_throws_when_the_root_or_the_real_home_is_relative()
    {
        string root = Root();
        Dictionary<string, string> env = Environment(root);

        AssertRefused(env, "relative/root", FakeRealHome());
        AssertRefused(env, root, "relative/home");
    }

    /// <summary>
    /// A root that is, or contains, the real home fails the guard.
    /// </summary>
    [Fact]
    public void Guard_throws_when_the_root_contains_the_real_home()
    {
        string root = Root();
        Dictionary<string, string> env = Environment(root);

        AssertRefused(env, root, root);
        AssertRefused(env, root, Path.Combine(root, "home"));
        AssertRefused(env, root, Path.Combine(root, "home") + Path.DirectorySeparatorChar);
    }

    /// <summary>
    /// A root under the real home's .local, .config, .cache or .opencode (or one of them) fails the guard.
    /// </summary>
    [Theory]
    [InlineData(".local")]
    [InlineData(".config")]
    [InlineData(".cache")]
    [InlineData(".opencode")]
    public void Guard_throws_when_the_root_is_under_a_protected_folder_of_the_real_home(string folder)
    {
        string realHome = FakeRealHome();
        string protectedDir = Path.Combine(realHome, folder);

        foreach (string root in new[] { protectedDir, Path.Combine(protectedDir, "share", "lw-x") })
        {
            AssertRefused(Environment(root), root, realHome);
        }
    }

    /// <summary>
    /// A root under the real home but outside the protected folders, or beside a folder whose name merely starts with
    /// a protected one, passes.
    /// </summary>
    [Fact]
    public void Guard_passes_for_a_root_in_the_real_home_outside_the_protected_folders()
    {
        string realHome = FakeRealHome();

        foreach (string root in new[] { Path.Combine(realHome, "scratch"), Path.Combine(realHome, ".localish", "x") })
        {
            HarnessHome.Guard(Environment(root), root, realHome);
        }
    }

    // ---- HarnessHome.StartInfo ----

    /// <summary>
    /// The start info's environment is exactly the home's dictionary: no variable of the test process comes through.
    /// </summary>
    [Fact]
    public void StartInfo_environment_is_exactly_the_homes_dictionary()
    {
        using HarnessHome home = HarnessHome.Create();

        System.Diagnostics.ProcessStartInfo psi = home.StartInfo("/bin/true", ["--one", "two words"], home.Work);

        Assert.Equal(home.Environment.Count, psi.Environment.Count);
        foreach ((string name, string value) in home.Environment)
        {
            Assert.Equal(value, psi.Environment[name]);
        }

        Assert.Equal(HarnessHome.ExplicitPath, psi.Environment["PATH"]);
        foreach (System.Collections.DictionaryEntry variable in System.Environment.GetEnvironmentVariables())
        {
            string name = (string)variable.Key;
            if (!home.Environment.ContainsKey(name))
            {
                Assert.False(psi.Environment.ContainsKey(name), name + " of the test process leaked into the start info");
            }
        }

        Assert.False(psi.UseShellExecute);
        Assert.Equal(home.Work, psi.WorkingDirectory);
        Assert.Equal(["--one", "two words"], psi.ArgumentList);
    }

    /// <summary>
    /// A failing guard means no start info: the call throws before it builds one. The environment cannot be changed
    /// from outside (issue #203), so the guard is made to fail by turning the XDG_CACHE_HOME folder into a symlink that
    /// leaves the root.
    /// </summary>
    [Fact]
    public void StartInfo_throws_when_the_guard_fails()
    {
        using HarnessHome home = HarnessHome.Create();
        string cache = home.Environment["XDG_CACHE_HOME"];
        _ = Directory.CreateDirectory(FakeRealHome());
        Directory.Delete(cache, recursive: true);
        _ = Directory.CreateSymbolicLink(cache, FakeRealHome());

        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => home.StartInfo("/bin/true", [], home.Work));

        Assert.Contains(NothingStarted, ex.Message, StringComparison.Ordinal);
        Assert.Contains("XDG_CACHE_HOME", ex.Message, StringComparison.Ordinal);
    }

    // ---- StubModel over loopback HTTP ----

    /// <summary>
    /// PROMPT_TOKENS and CACHED give the usage the code promises, non-streamed.
    /// </summary>
    [Fact]
    public async Task Stub_reports_the_marked_usage_in_a_plain_answerAsync()
    {
        await using StubModel stub = StubModel.Start();

        (int status, string text) = await PostAsync(stub, Body(stream: false, tools: false, ("user", "hi PROMPT_TOKENS=123 CACHED=45")));

        Assert.Equal(200, status);
        JsonNode answer = JsonNode.Parse(text)!;
        Assert.Equal(StubModel.AnswerText, (string)answer["choices"]![0]!["message"]!["content"]!);
        Assert.Equal("stop", (string)answer["choices"]![0]!["finish_reason"]!);
        JsonNode usage = answer["usage"]!;
        Assert.Equal(123, (int)usage["prompt_tokens"]!);
        Assert.Equal(StubModel.CompletionTokens, (int)usage["completion_tokens"]!);
        Assert.Equal(123 + StubModel.CompletionTokens, (int)usage["total_tokens"]!);
        Assert.Equal(45, (int)usage["prompt_tokens_details"]!["cached_tokens"]!);
    }

    /// <summary>
    /// Streamed: the text chunks carry no usage and the usage chunk (empty choices) comes last, before [DONE].
    /// </summary>
    [Fact]
    public async Task Stub_streams_the_usage_in_a_last_chunkAsync()
    {
        await using StubModel stub = StubModel.Start();

        (int status, string text) = await PostAsync(stub, Body(stream: true, tools: false, ("user", "PROMPT_TOKENS=200 CACHED=150")));

        Assert.Equal(200, status);
        List<JsonObject> chunks = Chunks(text);
        JsonObject last = chunks[^1];
        Assert.Empty(last["choices"]!.AsArray());
        Assert.Equal(200, (int)last["usage"]!["prompt_tokens"]!);
        Assert.Equal(150, (int)last["usage"]!["prompt_tokens_details"]!["cached_tokens"]!);
        Assert.Equal(StubModel.CompletionTokens, (int)last["usage"]!["completion_tokens"]!);
        Assert.All(chunks[..^1], chunk => Assert.Null(chunk["usage"]));
        Assert.Contains(chunks, chunk => chunk["choices"]!.AsArray().Count > 0 && (string?)chunk["choices"]![0]!["delta"]?["content"] == StubModel.AnswerText);
        Assert.Equal("stop", (string)chunks[^2]["choices"]![0]!["finish_reason"]!);
    }

    /// <summary>
    /// Without markers the usage is the default prompt tokens, nothing cached.
    /// </summary>
    [Fact]
    public async Task Stub_reports_default_usage_without_markersAsync()
    {
        await using StubModel stub = StubModel.Start();

        (_, string text) = await PostAsync(stub, Body(stream: false, tools: false, ("system", "PROMPT_TOKENS=999"), ("user", "hello")));

        JsonNode usage = JsonNode.Parse(text)!["usage"]!;
        Assert.Equal(StubMarkers.DefaultPromptTokens, (int)usage["prompt_tokens"]!);
        Assert.Equal(0, (int)usage["prompt_tokens_details"]!["cached_tokens"]!);
    }

    /// <summary>
    /// The markers are read from the last user message only.
    /// </summary>
    [Fact]
    public async Task Stub_reads_the_last_user_messageAsync()
    {
        await using StubModel stub = StubModel.Start();

        (_, string text) = await PostAsync(stub, Body(stream: false, tools: false, ("user", "PROMPT_TOKENS=1"), ("assistant", "ok"), ("user", "PROMPT_TOKENS=77"), ("assistant", "PROMPT_TOKENS=5")));

        Assert.Equal(77, (int)JsonNode.Parse(text)!["usage"]!["prompt_tokens"]!);
    }

    /// <summary>
    /// USE_TOOL gives one tool call, then text on the next request (the one that carries the tool result), plain.
    /// </summary>
    [Fact]
    public async Task Stub_calls_the_tool_once_then_answers_with_textAsync()
    {
        await using StubModel stub = StubModel.Start();
        const string User = "run USE_TOOL=read:{\"path\":\"a b.txt\"} now";

        (_, string first) = await PostAsync(stub, Body(stream: false, tools: true, ("user", User)));
        (_, string second) = await PostAsync(stub, Body(stream: false, tools: true, ("user", User), ("assistant", "calling"), ("tool", "file text")));

        JsonNode call = JsonNode.Parse(first)!["choices"]![0]!;
        Assert.Equal("tool_calls", (string)call["finish_reason"]!);
        JsonNode function = call["message"]!["tool_calls"]![0]!["function"]!;
        Assert.Equal("read", (string)function["name"]!);
        Assert.Equal("{\"path\":\"a b.txt\"}", (string)function["arguments"]!);
        JsonNode answer = JsonNode.Parse(second)!["choices"]![0]!;
        Assert.Equal("stop", (string)answer["finish_reason"]!);
        Assert.Equal(StubModel.AnswerText, (string)answer["message"]!["content"]!);
        Assert.Null(answer["message"]!["tool_calls"]);
    }

    /// <summary>
    /// The same, streamed: a tool call chunk, finish reason tool_calls, then text after the tool result.
    /// </summary>
    [Fact]
    public async Task Stub_streams_the_tool_call_then_textAsync()
    {
        await using StubModel stub = StubModel.Start();
        const string User = "USE_TOOL=bash:{\"command\":\"ls\"}";

        (_, string first) = await PostAsync(stub, Body(stream: true, tools: true, ("user", User)));
        (_, string second) = await PostAsync(stub, Body(stream: true, tools: true, ("user", User), ("assistant", "calling"), ("tool", "out")));

        List<JsonObject> calling = Chunks(first);
        JsonNode function = calling.Single(chunk => chunk["choices"]!.AsArray().Count > 0 && chunk["choices"]![0]!["delta"]!["tool_calls"] is not null)["choices"]![0]!["delta"]!["tool_calls"]![0]!["function"]!;
        Assert.Equal("bash", (string)function["name"]!);
        Assert.Equal("{\"command\":\"ls\"}", (string)function["arguments"]!);
        Assert.Contains(calling, chunk => chunk["choices"]!.AsArray().Count > 0 && (string?)chunk["choices"]![0]!["finish_reason"] is "tool_calls");
        List<JsonObject> answering = Chunks(second);
        Assert.DoesNotContain(answering, chunk => chunk["choices"]!.AsArray().Count > 0 && chunk["choices"]![0]!["delta"]!["tool_calls"] is not null);
        Assert.Contains(answering, chunk => chunk["choices"]!.AsArray().Count > 0 && (string?)chunk["choices"]![0]!["delta"]!["content"] == StubModel.AnswerText);
    }

    /// <summary>
    /// TOOL_STEPS=3 (issue #185): three tool calls in one turn, numbered call_stub_1 to 3, one per tool result back
    /// since the last user message, then text; with NO_USAGE none of the four answers has usage.
    /// </summary>
    [Fact]
    public async Task Stub_calls_the_tool_TOOL_STEPS_times_in_one_turn_then_answers_with_textAsync()
    {
        await using StubModel stub = StubModel.Start();
        const string User = "NO_USAGE TOOL_STEPS=3 USE_TOOL=bash:{\"command\":\"ls\"}";
        List<(string Role, string Content)> messages = [("user", User)];
        List<JsonNode> answers = [];

        for (int step = 0; step < 4; step++)
        {
            (_, string text) = await PostAsync(stub, Body(stream: false, tools: true, [.. messages]));
            answers.Add(JsonNode.Parse(text)!);
            messages.AddRange([("assistant", "calling"), ("tool", "out")]);
        }

        for (int step = 0; step < 3; step++)
        {
            JsonNode choice = answers[step]["choices"]![0]!;
            Assert.Equal("tool_calls", (string)choice["finish_reason"]!);
            Assert.Equal("call_stub_" + (step + 1).ToString(CultureInfo.InvariantCulture), (string)choice["message"]!["tool_calls"]![0]!["id"]!);
        }

        JsonNode last = answers[3]["choices"]![0]!;
        Assert.Equal("stop", (string)last["finish_reason"]!);
        Assert.Equal(StubModel.AnswerText, (string)last["message"]!["content"]!);
        Assert.All(answers, answer => Assert.Null(answer["usage"]));
    }

    /// <summary>
    /// TOOL_STEPS counts only the tool results after the last user message: a new user message starts the count again.
    /// </summary>
    [Fact]
    public async Task Stub_counts_tool_steps_from_the_last_user_messageAsync()
    {
        await using StubModel stub = StubModel.Start();
        const string User = "TOOL_STEPS=1 USE_TOOL=bash:{}";

        (_, string text) = await PostAsync(stub, Body(stream: true, tools: true, ("user", User), ("assistant", "calling"), ("tool", "out"), ("assistant", "done"), ("user", User)));

        List<JsonObject> chunks = Chunks(text);
        JsonNode call = chunks.Single(chunk => chunk["choices"]!.AsArray().Count > 0 && chunk["choices"]![0]!["delta"]!["tool_calls"] is not null)["choices"]![0]!["delta"]!["tool_calls"]![0]!;
        Assert.Equal("call_stub_1", (string)call["id"]!);
    }

    /// <summary>
    /// A USE_TOOL without an argument object calls the tool with <c>{}</c>.
    /// </summary>
    [Fact]
    public async Task Stub_calls_the_tool_with_empty_arguments_when_the_json_is_missingAsync()
    {
        await using StubModel stub = StubModel.Start();

        (_, string text) = await PostAsync(stub, Body(stream: false, tools: true, ("user", "USE_TOOL=todo:")));

        Assert.Equal("{}", (string)JsonNode.Parse(text)!["choices"]![0]!["message"]!["tool_calls"]![0]!["function"]!["arguments"]!);
    }

    /// <summary>
    /// NO_USAGE gives no usage, plain or streamed.
    /// </summary>
    [Fact]
    public async Task Stub_gives_no_usage_with_NO_USAGEAsync()
    {
        await using StubModel stub = StubModel.Start();

        (_, string plain) = await PostAsync(stub, Body(stream: false, tools: false, ("user", "NO_USAGE PROMPT_TOKENS=50")));
        (_, string streamed) = await PostAsync(stub, Body(stream: true, tools: false, ("user", "NO_USAGE PROMPT_TOKENS=50")));

        Assert.Null(JsonNode.Parse(plain)!["usage"]);
        Assert.Equal(StubModel.AnswerText, (string)JsonNode.Parse(plain)!["choices"]![0]!["message"]!["content"]!);
        List<JsonObject> chunks = Chunks(streamed);
        Assert.All(chunks, chunk => Assert.Null(chunk["usage"]));
        Assert.Contains(chunks, chunk => chunk["choices"]!.AsArray().Count > 0 && (string?)chunk["choices"]![0]!["delta"]?["content"] == StubModel.AnswerText);
    }

    /// <summary>
    /// HANG does not answer, even while other requests are answered, until the stub is disposed; then it ends aborted.
    /// </summary>
    [Fact]
    public async Task Stub_does_not_answer_HANG_until_disposedAsync()
    {
        StubModel stub = StubModel.Start();
        bool disposed = false;
        try
        {
            Task<(int Status, string Text)> hanging = PostAsync(stub, Body(stream: false, tools: false, ("user", "HANG")));

            (int status, _) = await PostAsync(stub, Body(stream: false, tools: false, ("user", "plain")));

            Assert.Equal(200, status);
            Assert.False(hanging.IsCompleted, "the HANG request was answered");

            await stub.DisposeAsync();
            disposed = true;
            string ended = string.Empty;
            try
            {
                ended = (await hanging).Text;
            }
            catch (HttpRequestException)
            {
                // Either way the request ended without a stub answer; an aborted response reaches the client as an
                // empty body on this platform and as a failed request on others.
            }

            Assert.DoesNotContain(StubModel.AnswerText, ended, StringComparison.Ordinal);
            Assert.True(hanging.IsCompleted);
        }
        finally
        {
            if (!disposed)
            {
                await stub.DisposeAsync();
            }
        }
    }

    /// <summary>
    /// Calls and bodies count every chat completion request in arrival order; AgentBodies keeps the ones with tools;
    /// another path is a 404 and not counted; a body that is not a JSON object is a 400 but is counted and kept.
    /// </summary>
    [Fact]
    public async Task Stub_counts_calls_and_keeps_bodiesAsync()
    {
        await using StubModel stub = StubModel.Start();
        Assert.Equal(0, stub.Calls);
        Assert.Empty(stub.Bodies);

        string title = Body(stream: false, tools: false, ("user", "title please"));
        string turn = Body(stream: false, tools: true, ("user", "do it"));
        _ = await PostAsync(stub, title);
        _ = await PostAsync(stub, turn);
        (int notFound, _) = await GetAsync(stub, "/v1/models");
        (int bad, _) = await PostAsync(stub, "not json");

        Assert.Equal(404, notFound);
        Assert.Equal(400, bad);
        Assert.Equal(3, stub.Calls);
        Assert.Equal([title, turn, "not json"], stub.Bodies);
        Assert.Equal([turn], stub.AgentBodies);
    }

    /// <summary>
    /// The base URL is on the loopback port the stub reports and ends in /v1.
    /// </summary>
    [Fact]
    public async Task Stub_listens_on_loopback_at_its_base_urlAsync()
    {
        await using StubModel stub = StubModel.Start();

        Assert.Equal("127.0.0.1", stub.BaseUrl.Host);
        Assert.Equal(stub.Port, stub.BaseUrl.Port);
        Assert.Equal("/v1", stub.BaseUrl.AbsolutePath);
    }

    // ---- StubMarkers ----

    /// <summary>
    /// A message without markers keeps every default.
    /// </summary>
    [Fact]
    public void Markers_default_without_markers()
    {
        Assert.Equal(new StubMarkers(PromptTokens: StubMarkers.DefaultPromptTokens, CachedTokens: 0, SlowSeconds: 0, ToolName: null, ToolArguments: null, NoUsage: false, Hang: false), StubMarkers.Parse("just a question"));
        Assert.Equal(StubMarkers.Parse(string.Empty), StubMarkers.Parse("just a question"));
        _ = Assert.Throws<ArgumentNullException>(() => StubMarkers.Parse(null!));
    }

    /// <summary>
    /// Each marker alone.
    /// </summary>
    [Fact]
    public void Markers_each_marker_alone()
    {
        Assert.Equal(321, StubMarkers.Parse("PROMPT_TOKENS=321").PromptTokens);
        Assert.Equal(0, StubMarkers.Parse("PROMPT_TOKENS=0").PromptTokens);
        Assert.Equal(40, StubMarkers.Parse("x CACHED=40 y").CachedTokens);
        Assert.Equal(2.5, StubMarkers.Parse("SLOW=2.5").SlowSeconds);
        Assert.Equal(3, StubMarkers.Parse("SLOW=3").SlowSeconds);
        Assert.True(StubMarkers.Parse("please NO_USAGE now").NoUsage);
        Assert.True(StubMarkers.Parse("HANG").Hang);
        StubMarkers tool = StubMarkers.Parse("USE_TOOL=read:{\"a\":{\"b\":[1,2]},\"c\":\"}\"} and more");
        Assert.Equal("read", tool.ToolName);
        Assert.Equal("{\"a\":{\"b\":[1,2]},\"c\":\"}\"}", tool.ToolArguments);
        Assert.Equal("[1,2]", StubMarkers.Parse("USE_TOOL=t:[1,2] x").ToolArguments);
        Assert.Equal("42", StubMarkers.Parse("USE_TOOL=t:42").ToolArguments);
    }

    /// <summary>
    /// <c>SLOW-&lt;n&gt;</c> counts only as a whole track part (the reload plugin's succession prompt names the track),
    /// and <c>SLOW=</c> outranks it.
    /// </summary>
    [Theory]
    [InlineData("(track hx-succession/SLOW-60, generation 2)", 60)]
    [InlineData("SLOW-7", 7)]
    [InlineData("track SLOW-5 x", 5)]
    [InlineData("SLOW=2 track a/SLOW-60", 2)]
    [InlineData("track a/SLOW-60x", 0)]
    [InlineData("track a/SLOW-60-b", 0)]
    [InlineData("track a/xSLOW-60", 0)]
    [InlineData("track a/SLOW-12345", 0)]
    [InlineData("track a/SLOW-", 0)]
    [InlineData("track a/SLOW-x SLOW-9", 9)]
    public void Markers_slow_track_part(string text, double seconds) => Assert.Equal(seconds, StubMarkers.Parse(text).SlowSeconds);

    /// <summary>
    /// Malformed numbers fall back to the defaults.
    /// </summary>
    [Theory]
    [InlineData("PROMPT_TOKENS=abc")]
    [InlineData("PROMPT_TOKENS=")]
    [InlineData("PROMPT_TOKENS=-5")]
    [InlineData("PROMPT_TOKENS=+5")]
    [InlineData("PROMPT_TOKENS=1.5")]
    [InlineData("PROMPT_TOKENS=99999999999")]
    [InlineData("PROMPT_TOKENS=abc PROMPT_TOKENS=5")]
    public void Markers_malformed_prompt_tokens_keep_the_default(string text)
        => Assert.Equal(StubMarkers.DefaultPromptTokens, StubMarkers.Parse(text).PromptTokens);

    /// <summary>
    /// Malformed cached and slow values fall back to 0.
    /// </summary>
    [Theory]
    [InlineData("CACHED=x", "SLOW=x")]
    [InlineData("CACHED=-1", "SLOW=-1")]
    [InlineData("CACHED=1.5", "SLOW=1e3")]
    [InlineData("CACHED=", "SLOW=")]
    public void Markers_malformed_cached_and_slow_keep_zero(string cached, string slow)
    {
        StubMarkers markers = StubMarkers.Parse(cached + " " + slow);

        Assert.Equal(0, markers.CachedTokens);
        Assert.Equal(0, markers.SlowSeconds);
    }

    /// <summary>
    /// NO_USAGE and HANG count only as whole words.
    /// </summary>
    [Theory]
    [InlineData("xNO_USAGE")]
    [InlineData("NO_USAGES")]
    [InlineData("NO_USAGE,")]
    [InlineData("no_usage")]
    public void Markers_flags_need_the_whole_word(string text)
    {
        Assert.False(StubMarkers.Parse(text).NoUsage);
        Assert.False(StubMarkers.Parse(text.Replace("NO_USAGE", "HANG", StringComparison.Ordinal)).Hang);
    }

    /// <summary>
    /// A malformed USE_TOOL: no colon or no name means no tool; a missing, broken or cut-off JSON value means
    /// <c>{}</c>.
    /// </summary>
    [Theory]
    [InlineData("USE_TOOL=bash", null, null)]
    [InlineData("USE_TOOL=", null, null)]
    [InlineData("USE_TOOL=:{}", null, null)]
    [InlineData("USE_TOOL=bash:", "bash", "{}")]
    [InlineData("USE_TOOL=bash:nope", "bash", "{}")]
    [InlineData("USE_TOOL=bash:{\"a\":", "bash", "{}")]
    [InlineData("USE_TOOL=bash:{\"a\":1", "bash", "{}")]
    public void Markers_malformed_use_tool(string text, string? name, string? arguments)
    {
        StubMarkers markers = StubMarkers.Parse(text);

        Assert.Equal(name, markers.ToolName);
        Assert.Equal(arguments, markers.ToolArguments);
    }

    /// <summary>
    /// The name runs to the first colon after the marker, whitespace included, so a USE_TOOL with no colon of its own
    /// takes a later colon of the message. This pins what the code does.
    /// </summary>
    [Fact]
    public void Markers_use_tool_name_runs_to_the_next_colon_even_across_words()
    {
        StubMarkers markers = StubMarkers.Parse("USE_TOOL=bash and then: {}");

        Assert.Equal("bash and then", markers.ToolName);
        Assert.Equal(" {}", markers.ToolArguments);
        Assert.Equal(" {\"a\":1}", StubMarkers.Parse("USE_TOOL=read: {\"a\":1}").ToolArguments);
    }

    /// <summary>
    /// Several markers in one message are all read; of a repeated one the first counts.
    /// </summary>
    [Fact]
    public void Markers_two_or_more_in_one_message()
    {
        StubMarkers all = StubMarkers.Parse("PROMPT_TOKENS=7 CACHED=3 SLOW=0.5\nUSE_TOOL=read:{\"p\":1} NO_USAGE HANG");
        Assert.Equal(new StubMarkers(7, 3, 0.5, "read", "{\"p\":1}", NoUsage: true, Hang: true), all);

        StubMarkers afterTool = StubMarkers.Parse("USE_TOOL=read:{\"p\":1} PROMPT_TOKENS=9 CACHED=2");
        Assert.Equal("{\"p\":1}", afterTool.ToolArguments);
        Assert.Equal(9, afterTool.PromptTokens);
        Assert.Equal(2, afterTool.CachedTokens);

        StubMarkers twice = StubMarkers.Parse("PROMPT_TOKENS=11 PROMPT_TOKENS=22 USE_TOOL=a:{} USE_TOOL=b:{\"x\":1}");
        Assert.Equal(11, twice.PromptTokens);
        Assert.Equal("a", twice.ToolName);
        Assert.Equal("{}", twice.ToolArguments);
    }

    /// <summary>
    /// The failure markers alone and together: FAIL_STATUS with a JSON FAIL_BODY that holds spaces, FAIL_TIMES and
    /// RETRY_AFTER; without FAIL_STATUS nothing fails.
    /// </summary>
    [Fact]
    public void Markers_failure_markers()
    {
        Assert.Null(StubMarkers.Parse("just a question").FailStatus);
        Assert.False(StubMarkers.Parse("FAIL_TIMES=2 RETRY_AFTER=1 FAIL_BODY={}").FailsAfter(0));
        Assert.Equal(429, StubMarkers.Parse("FAIL_STATUS=429").FailStatus);
        Assert.Equal(3, StubMarkers.Parse("x FAIL_TIMES=3").FailTimes);
        Assert.Equal(20, StubMarkers.Parse("RETRY_AFTER=20 y").RetryAfterSeconds);

        StubMarkers all = StubMarkers.Parse("FAIL_STATUS=429 FAIL_BODY={\"error\":{\"code\":\"1308\",\"message\":\"Usage limit reached for 5 hour\"}} FAIL_TIMES=2 RETRY_AFTER=1 PROMPT_TOKENS=4");
        Assert.Equal(new StubMarkers(4, 0, 0, ToolName: null, ToolArguments: null, NoUsage: false, Hang: false, FailStatus: 429, FailBody: "{\"error\":{\"code\":\"1308\",\"message\":\"Usage limit reached for 5 hour\"}}", FailTimes: 2, RetryAfterSeconds: 1), all);
    }

    /// <summary>
    /// A malformed failure marker keeps its default: a status outside 100-599 or not a number does not fail, a body that
    /// is not JSON is no body, a malformed FAIL_TIMES or RETRY_AFTER is absent.
    /// </summary>
    [Theory]
    [InlineData("FAIL_STATUS=99")]
    [InlineData("FAIL_STATUS=600")]
    [InlineData("FAIL_STATUS=-429")]
    [InlineData("FAIL_STATUS=abc")]
    [InlineData("FAIL_STATUS=")]
    public void Markers_malformed_fail_status_does_not_fail(string text) => Assert.False(StubMarkers.Parse(text).FailsAfter(0));

    /// <summary>
    /// The malformed body, count and Retry-After variants.
    /// </summary>
    [Fact]
    public void Markers_malformed_fail_body_times_and_retry_after()
    {
        StubMarkers markers = StubMarkers.Parse("FAIL_STATUS=500 FAIL_BODY={\"open\": FAIL_TIMES=x RETRY_AFTER=1.5");
        Assert.Equal(500, markers.FailStatus);
        Assert.Null(markers.FailBody);
        Assert.Null(markers.FailTimes);
        Assert.Null(markers.RetryAfterSeconds);
        Assert.True(markers.FailsAfter(1000));
    }

    /// <summary>
    /// FAIL_TIMES counts the failures before: n fail, the next one does not; without FAIL_TIMES every one fails, and
    /// FAIL_TIMES=0 none.
    /// </summary>
    [Fact]
    public void Markers_fail_times_counts_the_failures_before()
    {
        StubMarkers twice = StubMarkers.Parse("FAIL_STATUS=429 FAIL_TIMES=2");
        Assert.True(twice.FailsAfter(0));
        Assert.True(twice.FailsAfter(1));
        Assert.False(twice.FailsAfter(2));
        Assert.True(StubMarkers.Parse("FAIL_STATUS=429").FailsAfter(int.MaxValue));
        Assert.False(StubMarkers.Parse("FAIL_STATUS=429 FAIL_TIMES=0").FailsAfter(0));
    }

    /// <summary>
    /// TOOL_STEPS (issue #185) is a count above zero; absent, zero or malformed it is null (one tool call).
    /// </summary>
    [Theory]
    [InlineData("TOOL_STEPS=3 USE_TOOL=bash:{}", 3)]
    [InlineData("USE_TOOL=bash:{} TOOL_STEPS=1", 1)]
    [InlineData("USE_TOOL=bash:{}", null)]
    [InlineData("TOOL_STEPS=0", null)]
    [InlineData("TOOL_STEPS=-2", null)]
    [InlineData("TOOL_STEPS=two", null)]
    [InlineData("TOOL_STEPS=", null)]
    public void Markers_tool_steps(string text, int? steps) => Assert.Equal(steps, StubMarkers.Parse(text).ToolSteps);

    /// <summary>
    /// The stub answers a FAIL_STATUS request with the status, the FAIL_BODY (or the default body) as JSON and the
    /// Retry-After header; FAIL_TIMES counts per message and kind (an agent turn and a side call apart), then the stub
    /// answers normally; every request is counted and kept.
    /// </summary>
    [Fact]
    public async Task Stub_fails_with_status_body_and_retry_afterAsync()
    {
        await using StubModel stub = StubModel.Start();
        const string Limited = "FAIL_STATUS=429 FAIL_TIMES=2 RETRY_AFTER=7 FAIL_BODY={\"error\":{\"code\":\"1308\",\"message\":\"Usage limit reached\"}}";

        (int status1, string body1, string? retry1) = await PostRawAsync(stub, Body(stream: true, tools: true, ("user", Limited)));
        (int sideStatus, _, _) = await PostRawAsync(stub, Body(stream: false, tools: false, ("user", Limited)));
        (int status2, _, _) = await PostRawAsync(stub, Body(stream: true, tools: true, ("user", Limited)));
        (int status3, string body3, string? retry3) = await PostRawAsync(stub, Body(stream: false, tools: true, ("user", Limited)));
        (int plain, string plainBody, string? plainRetry) = await PostRawAsync(stub, Body(stream: false, tools: false, ("user", "FAIL_STATUS=503")));

        Assert.Equal(429, status1);
        Assert.Equal("{\"error\":{\"code\":\"1308\",\"message\":\"Usage limit reached\"}}", body1);
        Assert.Equal("7", retry1);
        Assert.Equal(429, sideStatus);
        Assert.Equal(429, status2);
        Assert.Equal(200, status3);
        Assert.Equal(StubModel.AnswerText, (string)JsonNode.Parse(body3)!["choices"]![0]!["message"]!["content"]!);
        Assert.Null(retry3);
        Assert.Equal(503, plain);
        Assert.Equal(StubMarkers.DefaultFailBody, plainBody);
        Assert.Null(plainRetry);
        Assert.Equal(5, stub.Calls);
        Assert.Equal(4, stub.Failures);
        Assert.Equal(5, stub.Arrivals.Count);
        Assert.True(stub.Arrivals.Zip(stub.Arrivals.Skip(1)).All(pair => pair.First <= pair.Second));
    }

    // ---- V1ReadOnlyBelt ----

    /// <summary>
    /// A v1 folder that exists on a writable fake home (not on a read-only mount of this process's mount table) is
    /// refused by the mount check, which runs first (issue #203): the message names it and run.sh, and no probe is
    /// written into it. The "is writable" refusal needs a mount table that says read-only (HarnessBeltSelfTests).
    /// </summary>
    [Theory]
    [InlineData(".local/share/opencode")]
    [InlineData(".local/state/opencode")]
    [InlineData(".config/opencode")]
    [InlineData(".cache/opencode")]
    [InlineData(".opencode")]
    public void Belt_throws_for_a_v1_folder_not_on_a_read_only_mount_and_leaves_no_probe(string folder)
    {
        string home = Path.Combine(_base, "belt-home");
        string dir = Path.GetFullPath(Path.Combine(home, folder));
        _ = Directory.CreateDirectory(dir);

        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => V1ReadOnlyBelt.Require(home));

        Assert.Contains(dir + " is not on a read-only mount", ex.Message, StringComparison.Ordinal);
        Assert.Contains("tests/harness/run.sh", ex.Message, StringComparison.Ordinal);
        Assert.Contains(NothingStarted, ex.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(dir, V1ReadOnlyBelt.ProbePrefix + "*"));
    }

    /// <summary>
    /// A home without any v1 folder is refused (issue #203: a missing folder fails closed, run.sh creates and mounts
    /// every one), every folder is named, and nothing is created in its place.
    /// </summary>
    [Fact]
    public void Belt_throws_for_missing_v1_folders_and_creates_nothing()
    {
        string home = Path.Combine(_base, "belt-bare-home");
        _ = Directory.CreateDirectory(home);

        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => V1ReadOnlyBelt.Require(home));

        Assert.Contains("does not exist", ex.Message, StringComparison.Ordinal);
        Assert.Contains("tests/harness/run.sh", ex.Message, StringComparison.Ordinal);
        Assert.Contains(NothingStarted, ex.Message, StringComparison.Ordinal);
        foreach (string folder in V1ReadOnlyBelt.Folders)
        {
            Assert.Contains(Path.GetFullPath(Path.Combine(home, folder)), ex.Message, StringComparison.Ordinal);
        }

        Assert.Empty(Directory.EnumerateFileSystemEntries(home));
    }

    /// <summary>
    /// The refusals a read-only folder gives (EROFS, access denied) pass; any other failure of the probe is refused
    /// (fail closed). The probe is created through an injected function, since a test cannot make a folder read-only
    /// without root; the five folders exist and the injected mount table puts them on a read-only mount (issue #203).
    /// </summary>
    [Fact]
    public void Belt_classifies_the_probe_failures()
    {
        string home = HarnessBeltSelfTests.FullV1Home(Path.Combine(_base, "belt-fake-ro"));
        string mounts = HarnessBeltSelfTests.ReadOnlyMountInfo(home);

        V1ReadOnlyBelt.Require(home, _ => throw new IOException("Read-only file system", V1ReadOnlyBelt.Erofs), () => mounts);
        V1ReadOnlyBelt.Require(home, _ => throw new UnauthorizedAccessException("denied"), () => mounts);

        InvalidOperationException other = Assert.Throws<InvalidOperationException>(
            () => V1ReadOnlyBelt.Require(home, _ => throw new IOException("No space left on device", 28), () => mounts));
        Assert.Contains(NothingStarted, other.Message, StringComparison.Ordinal);
        _ = Assert.Throws<InvalidOperationException>(() => V1ReadOnlyBelt.Require(home, _ => throw new IOException("plain"), () => mounts));

        Assert.True(V1ReadOnlyBelt.IsReadOnlyRefusal(new IOException("x", 30)));
        Assert.True(V1ReadOnlyBelt.IsReadOnlyRefusal(new UnauthorizedAccessException()));
        Assert.False(V1ReadOnlyBelt.IsReadOnlyRefusal(new IOException("x", 13)));
        Assert.False(V1ReadOnlyBelt.IsReadOnlyRefusal(new InvalidOperationException()));
    }

    // ---- V1Sentinel ----

    /// <summary>
    /// Nothing changed and unrelated new files report nothing.
    /// </summary>
    [Fact]
    public void Sentinel_reports_nothing_when_unchanged_or_only_unrelated_things_change()
    {
        string home = FakeV1Home();
        V1Sentinel sentinel = new(home, ReportFile());
        Assert.Null(sentinel.Report());

        File.WriteAllText(Path.Combine(home, ".claude.json.lock"), "lock");
        File.WriteAllText(Path.Combine(home, ".local", "share", "opencode", "other.txt"), "x");
        Assert.Null(sentinel.Report());
        Assert.False(File.Exists(ReportFile()));
    }

    /// <summary>
    /// A changed database size is reported, appended to the report file, and does not fail (mtime restored, so only
    /// the size differs).
    /// </summary>
    [Fact]
    public void Sentinel_reports_a_database_size_change_without_failing()
    {
        string home = FakeV1Home();
        string db = Database(home);
        DateTime mtime = File.GetLastWriteTimeUtc(db);
        V1Sentinel sentinel = new(home, ReportFile());

        File.WriteAllBytes(db, new byte[2048]);
        File.SetLastWriteTimeUtc(db, mtime);

        string? report = sentinel.Report();
        Assert.NotNull(report);
        Assert.Contains("size=1024", report, StringComparison.Ordinal);
        Assert.Contains("size=2048", report, StringComparison.Ordinal);
        _ = sentinel.Report();
        string written = File.ReadAllText(ReportFile());
        Assert.Contains("size=2048", written, StringComparison.Ordinal);
        Assert.Equal(2, written.Split("v1 sentinel:").Length - 1);
    }

    /// <summary>
    /// A changed database mtime (same size) is reported, not failed.
    /// </summary>
    [Fact]
    public void Sentinel_reports_a_database_mtime_change_without_failing()
    {
        string home = FakeV1Home();
        string db = Database(home);
        V1Sentinel sentinel = new(home, ReportFile());

        File.SetLastWriteTimeUtc(db, File.GetLastWriteTimeUtc(db).AddMinutes(5));

        Assert.NotNull(sentinel.Report());
    }

    /// <summary>
    /// A database that appears, or disappears, is reported, not failed.
    /// </summary>
    [Fact]
    public void Sentinel_reports_a_database_that_appears_or_disappears()
    {
        string home = FakeV1Home();
        string db = Database(home);
        V1Sentinel present = new(home, ReportFile());
        File.Delete(db);
        Assert.Contains("absent", present.Report(), StringComparison.Ordinal);

        V1Sentinel absent = new(home, ReportFile());
        Assert.Null(absent.Report());
        File.WriteAllBytes(db, new byte[16]);
        Assert.Contains("size=16", absent.Report(), StringComparison.Ordinal);
    }

    /// <summary>
    /// A new, or a removed, plugin file fails while the plugins folder is writable (as a fake home's is).
    /// </summary>
    [Fact]
    public void Sentinel_fails_when_the_plugins_listing_changes_in_a_writable_folder()
    {
        string home = FakeV1Home();
        string plugins = Path.Combine(home, ".config", "opencode", "plugins");
        V1Sentinel sentinel = new(home, ReportFile());

        File.WriteAllText(Path.Combine(plugins, "new.js"), "x");
        XunitException ex = Assert.ThrowsAny<XunitException>(() => sentinel.Report());
        Assert.Contains("not read-only", ex.Message, StringComparison.Ordinal);

        V1Sentinel again = new(home, ReportFile());
        Assert.Null(again.Report());
        File.Delete(Path.Combine(plugins, "old.js"));
        _ = Assert.ThrowsAny<XunitException>(() => again.Report());
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(home, ".config", "opencode"), V1ReadOnlyBelt.ProbePrefix + "*"));
    }

    /// <summary>
    /// A plugins folder that did not exist (nor its .config/opencode) and now does fails.
    /// </summary>
    [Fact]
    public void Sentinel_fails_when_the_plugins_folder_appears()
    {
        string home = Path.Combine(_base, "bare-home");
        _ = Directory.CreateDirectory(home);
        V1Sentinel sentinel = new(home, ReportFile());
        Assert.Null(sentinel.Report());

        _ = Directory.CreateDirectory(Path.Combine(home, ".config", "opencode", "plugins"));

        _ = Assert.ThrowsAny<XunitException>(() => sentinel.Report());
    }

    /// <summary>
    /// A -wal or -shm that appears, and an existing one that changes, are reported, not failed.
    /// </summary>
    [Fact]
    public void Sentinel_reports_wal_and_shm_changes_without_failing()
    {
        string home = FakeV1Home();
        string wal = Database(home) + "-wal";
        string shm = Database(home) + "-shm";
        V1Sentinel absent = new(home, ReportFile());

        File.WriteAllBytes(wal, new byte[8]);
        Assert.Contains("-wal size=8", absent.Report(), StringComparison.Ordinal);
        File.Delete(wal);
        Assert.Null(absent.Report());
        File.WriteAllBytes(shm, new byte[8]);
        Assert.Contains("-shm size=8", absent.Report(), StringComparison.Ordinal);
        File.Delete(shm);

        File.WriteAllBytes(wal, new byte[8]);
        File.WriteAllBytes(shm, new byte[8]);
        V1Sentinel present = new(home, ReportFile());
        File.WriteAllBytes(wal, new byte[4096]);
        File.SetLastWriteTimeUtc(wal, File.GetLastWriteTimeUtc(wal).AddMinutes(9));
        File.WriteAllBytes(shm, new byte[64]);
        Assert.Contains("-wal size=4096", present.Report(), StringComparison.Ordinal);
    }

    // ---- RealHomeListing ----

    /// <summary>
    /// <see cref="RealHomeListing"/> reads the process's own HOME and has no way to be given another, so a fake home
    /// cannot be used and only the unchanged case is tested here (read-only, against the real home): a listing taken
    /// and checked at once reports nothing. The new-entry cases are not tested: they would have to create entries in
    /// the real home, or change the process HOME under the other tests.
    /// </summary>
    [Fact]
    public void RealHomeListing_reports_nothing_when_nothing_is_created()
    {
        RealHomeListing listing = new(ReportFile());

        Assert.Null(listing.Report());
    }

    // ---- helpers ----

    private static async Task<(int Status, string Text)> PostAsync(StubModel stub, string body)
    {
        using HttpClient client = new();
        using CancellationTokenSource bound = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        bound.CancelAfter(_bound);
        using StringContent content = new(body, Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await client.PostAsync(new Uri(stub.BaseUrl, "/v1/chat/completions"), content, bound.Token);
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(bound.Token));
    }

    private static async Task<(int Status, string Text, string? RetryAfter)> PostRawAsync(StubModel stub, string body)
    {
        using HttpClient client = new();
        using CancellationTokenSource bound = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        bound.CancelAfter(_bound);
        using StringContent content = new(body, Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await client.PostAsync(new Uri(stub.BaseUrl, "/v1/chat/completions"), content, bound.Token);
        string? retryAfter = response.Headers.TryGetValues("Retry-After", out IEnumerable<string>? values) ? string.Join(',', values) : null;
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(bound.Token), retryAfter);
    }

    private static async Task<(int Status, string Text)> GetAsync(StubModel stub, string path)
    {
        using HttpClient client = new();
        using CancellationTokenSource bound = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        bound.CancelAfter(_bound);
        using HttpResponseMessage response = await client.GetAsync(new Uri(stub.BaseUrl, path), bound.Token);
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(bound.Token));
    }

    private static string Body(bool stream, bool tools, params (string Role, string Content)[] messages)
    {
        JsonArray list = [];
        foreach ((string role, string content) in messages)
        {
            list.Add(new JsonObject { ["role"] = role, ["content"] = content });
        }

        JsonObject body = new() { ["model"] = HarnessHome.StubModelId, ["stream"] = stream, ["messages"] = list };
        if (tools)
        {
            body["tools"] = new JsonArray(new JsonObject { ["type"] = "function", ["function"] = new JsonObject { ["name"] = "read" } });
        }

        return body.ToJsonString();
    }

    private static List<JsonObject> Chunks(string sse)
    {
        string[] events = sse.Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("data: [DONE]", events[^1]);
        List<JsonObject> chunks = [];
        foreach (string entry in events[..^1])
        {
            Assert.StartsWith("data: ", entry, StringComparison.Ordinal);
            chunks.Add(JsonNode.Parse(entry["data: ".Length..])!.AsObject());
        }

        return chunks;
    }

    /// <summary>
    /// A guard environment for <paramref name="root"/>: every isolated variable under it.
    /// </summary>
    internal static Dictionary<string, string> Environment(string root)
    {
        string home = Path.Combine(root, "home");
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["PATH"] = HarnessHome.ExplicitPath,
            ["HOME"] = home,
            ["XDG_DATA_HOME"] = Path.Combine(home, ".local", "share"),
            ["XDG_STATE_HOME"] = Path.Combine(home, ".local", "state"),
            ["XDG_CONFIG_HOME"] = Path.Combine(home, ".config"),
            ["XDG_CACHE_HOME"] = Path.Combine(home, ".cache"),
            ["TMPDIR"] = Path.Combine(root, "tmp"),
        };
    }

    /// <summary>
    /// The guard refuses, with "nothing is started" and <paramref name="mentions"/> in the message.
    /// </summary>
    internal static void AssertRefused(IReadOnlyDictionary<string, string> env, string root, string realHome, string? mentions = null)
    {
        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => HarnessHome.Guard(env, root, realHome));

        Assert.Contains(NothingStarted, ex.Message, StringComparison.Ordinal);
        Assert.Contains(mentions ?? NothingStarted, ex.Message, StringComparison.Ordinal);
    }

    private static string Database(string home) => Path.Combine(home, ".local", "share", "opencode", "opencode.db");

    private string ReportFile() => Path.Combine(_base, "report", "v1-sentinel.txt");

    private string Root() => Path.Combine(_base, "root");

    private string FakeRealHome() => Path.Combine(_base, "real-home");

    private string FakeV1Home()
    {
        string home = Path.Combine(_base, "v1-home");
        _ = Directory.CreateDirectory(Path.GetDirectoryName(Database(home))!);
        File.WriteAllBytes(Database(home), new byte[1024]);
        string plugins = Path.Combine(home, ".config", "opencode", "plugins");
        _ = Directory.CreateDirectory(plugins);
        File.WriteAllText(Path.Combine(plugins, "old.js"), "x");
        return home;
    }
}
