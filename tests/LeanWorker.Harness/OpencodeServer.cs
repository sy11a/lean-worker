using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Harness;

/// <summary>
/// <c>opencode serve --port &lt;free port&gt;</c> with a <see cref="HarnessHome"/> environment (spec S1, S3). Started
/// once <c>GET /api/info</c> answers with a version; stopped with SIGTERM, then killed after 10 s; killed with its
/// process tree at once when the case failed.
/// </summary>
internal sealed class OpencodeServer : IAsyncDisposable
{
    /// <summary>
    /// The HTTP Basic user of the server.
    /// </summary>
    public const string User = "opencode";

    private static readonly TimeSpan _startLimit = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan _stopGrace = TimeSpan.FromSeconds(10);

    private readonly Process _process;
    private readonly string _password;
    private readonly StringBuilder _output = new();
    private bool _stopped;
    private bool _started;

    private OpencodeServer(Process process, Uri url, string password)
    {
        _process = process;
        Url = url;
        _password = password;
        _process.OutputDataReceived += (_, e) => Append(e.Data);
        _process.ErrorDataReceived += (_, e) => Append(e.Data);
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();
        _process.StandardInput.Close();
    }

    /// <summary>
    /// The server's base URL (loopback).
    /// </summary>
    public Uri Url { get; }

    /// <summary>
    /// The HTTP Basic header of every authenticated request (user <see cref="User"/>, the home's password).
    /// </summary>
    public AuthenticationHeaderValue Authorization => new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(User + ":" + _password)));

    /// <summary>
    /// <c>GET <paramref name="pathAndQuery"/></c> with the password: the HTTP status and the body.
    /// </summary>
    public async Task<(int Status, string Body)> GetAsync(string pathAndQuery, CancellationToken cancel)
    {
        using HttpRequestMessage request = new(HttpMethod.Get, new Uri(Url, pathAndQuery));
        return await SendAsync(request, cancel);
    }

    /// <summary>
    /// <c>POST <paramref name="pathAndQuery"/></c> with the password and an empty JSON object as the body: the HTTP
    /// status and the body.
    /// </summary>
    public async Task<(int Status, string Body)> PostAsync(string pathAndQuery, CancellationToken cancel)
    {
        using HttpRequestMessage request = new(HttpMethod.Post, new Uri(Url, pathAndQuery));
        request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        return await SendAsync(request, cancel);
    }

    private async Task<(int Status, string Body)> SendAsync(HttpRequestMessage request, CancellationToken cancel)
    {
        using HttpClient client = new() { Timeout = TimeSpan.FromSeconds(10) };
        request.Headers.Authorization = Authorization;
        using HttpResponseMessage response = await client.SendAsync(request, cancel);
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(cancel));
    }

    /// <summary>
    /// What the server printed so far, both streams.
    /// </summary>
    public string Output
    {
        get
        {
            lock (_output)
            {
                return _output.ToString();
            }
        }
    }

    /// <summary>
    /// Starts the server of <paramref name="binary"/> in <paramref name="home"/> (through its guard). The owner awaits
    /// <see cref="WaitUntilAnsweringAsync"/> next and disposes the server in every case.
    /// </summary>
    public static OpencodeServer Start(HarnessHome home, string binary)
    {
        ArgumentNullException.ThrowIfNull(home);
        int port = LoopbackPort.Free();
        ProcessStartInfo psi = home.StartInfo(binary, ["serve", "--port", port.ToString(CultureInfo.InvariantCulture)], home.Work);
        return new OpencodeServer(
            Process.Start(psi) ?? throw new InvalidOperationException("opencode serve did not start"),
            new Uri("http://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture)),
            home.Password);
    }

    /// <summary>
    /// Starts <c>opencode serve --port &lt;port&gt;</c> on a given port (a restart on the same port, spec S6).
    /// </summary>
    public static OpencodeServer StartOnPort(HarnessHome home, string binary, int port)
    {
        ArgumentNullException.ThrowIfNull(home);
        ProcessStartInfo psi = home.StartInfo(binary, ["serve", "--port", port.ToString(CultureInfo.InvariantCulture)], home.Work);
        return new OpencodeServer(
            Process.Start(psi) ?? throw new InvalidOperationException("opencode serve did not start"),
            new Uri("http://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture)),
            home.Password);
    }

    /// <summary>
    /// Starts <c>opencode serve --service</c> (spec S6) after writing the home's service settings,
    /// <c>$XDG_CONFIG_HOME/opencode/service.json</c> = <c>{port, password}</c>; the managed service registers under the
    /// temp home's <c>$XDG_STATE_HOME</c>.
    /// </summary>
    public static OpencodeServer StartService(HarnessHome home, string binary, int port)
    {
        ArgumentNullException.ThrowIfNull(home);
        string settings = Path.Combine(home.Environment["XDG_CONFIG_HOME"], "opencode", "service.json");
        _ = Directory.CreateDirectory(Path.GetDirectoryName(settings)!);
        File.WriteAllText(settings, new JsonObject { ["port"] = port, ["password"] = home.Password }.ToJsonString());
        ProcessStartInfo psi = home.StartInfo(binary, ["serve", "--service"], home.Work);
        return new OpencodeServer(
            Process.Start(psi) ?? throw new InvalidOperationException("opencode serve --service did not start"),
            new Uri("http://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture)),
            home.Password);
    }

    /// <summary>
    /// Starts <c>opencode &lt;args&gt;</c> (a <c>serve</c> command line listening on <paramref name="port"/>) with the
    /// home's environment changed by <paramref name="environment"/>: a null value removes the variable (HX-M7-plugin-load
    /// starts one without <c>OPENCODE_PASSWORD</c>), any other value sets it. PATH and the isolated variables of spec 0.3
    /// cannot be changed this way: naming one throws and nothing is started.
    /// </summary>
    public static OpencodeServer StartWith(HarnessHome home, string binary, int port, IReadOnlyList<string> args, IReadOnlyDictionary<string, string?> environment)
    {
        ArgumentNullException.ThrowIfNull(home);
        return StartIn(home, binary, port, args, environment, home.Work, home.Password);
    }

    /// <summary>
    /// <see cref="StartWith"/> in the working directory <paramref name="workingDirectory"/> (under the home's root, checked
    /// by <see cref="HarnessHome.StartInfo"/>; HX-V3-pins starts the server in the v2 home, as the unit does), the API
    /// authenticated with <paramref name="password"/> (a <c>serve --service</c> server reads its own from service.json).
    /// </summary>
    public static OpencodeServer StartIn(HarnessHome home, string binary, int port, IReadOnlyList<string> args, IReadOnlyDictionary<string, string?> environment,
                                         string workingDirectory, string password)
    {
        ArgumentNullException.ThrowIfNull(home);
        ArgumentNullException.ThrowIfNull(environment);
        foreach (string name in environment.Keys)
        {
            if (name is "PATH" || HarnessHome.IsolatedVariables.Contains(name, StringComparer.Ordinal))
            {
                throw new InvalidOperationException("harness guard: " + name + " cannot be changed for one server; nothing is started");
            }
        }

        ProcessStartInfo psi = home.StartInfo(binary, args, workingDirectory);
        foreach ((string name, string? value) in environment)
        {
            if (value is null)
            {
                _ = psi.Environment.Remove(name);
            }
            else
            {
                psi.Environment[name] = value;
            }
        }

        return new OpencodeServer(
            Process.Start(psi) ?? throw new InvalidOperationException("opencode serve did not start"),
            new Uri("http://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture)),
            password);
    }

    /// <summary>
    /// The process id of the started <c>serve</c> process.
    /// </summary>
    public int ProcessId => _process.Id;

    /// <summary>
    /// Whether the started <c>serve</c> process has ended.
    /// </summary>
    public bool HasExited => _process.HasExited;

    /// <summary>
    /// An API client of this server for the project <paramref name="directory"/> (none when null); the caller
    /// disposes it.
    /// </summary>
    public OpencodeApi Api(string? directory) => new(Url, _password, directory);

    /// <summary>
    /// <c>GET /api/info</c>, with or without the password: the HTTP status and the <c>version</c> field (null when
    /// absent or when the server did not answer).
    /// </summary>
    public async Task<(int Status, string? Version)> InfoAsync(bool withPassword, CancellationToken cancel)
    {
        using HttpClient client = new() { Timeout = TimeSpan.FromSeconds(5) };
        using HttpRequestMessage request = new(HttpMethod.Get, new Uri(Url, "/api/info"));
        if (withPassword)
        {
            request.Headers.Authorization = Authorization;
        }

        try
        {
            using HttpResponseMessage response = await client.SendAsync(request, cancel);
            string body = await response.Content.ReadAsStringAsync(cancel);
            string? version = null;
            if (response.IsSuccessStatusCode)
            {
                try
                {
                    version = JsonNode.Parse(body)?["version"] is JsonValue v && v.TryGetValue(out string? text) ? text : null;
                }
                catch (System.Text.Json.JsonException)
                {
                    version = null;
                }
            }

            return ((int)response.StatusCode, version);
        }
        catch (HttpRequestException)
        {
            return (0, null);
        }
        catch (TaskCanceledException) when (!cancel.IsCancellationRequested)
        {
            return (0, null);
        }
    }

    /// <summary>
    /// SIGTERM, then a kill of the process tree when it has not ended after 10 s.
    /// </summary>
    public async Task StopAsync(CancellationToken cancel)
    {
        if (_stopped)
        {
            return;
        }

        _stopped = true;
        if (_process.HasExited)
        {
            return;
        }

        await SignalTermAsync(_process.Id, cancel);
        try
        {
            await _process.WaitForExitAsync(cancel).WaitAsync(_stopGrace, TimeProvider.System, cancel);
        }
        catch (TimeoutException)
        {
            _process.Kill(entireProcessTree: true);
            await _process.WaitForExitAsync(cancel);
        }
    }

    /// <summary>
    /// Kills the process tree at once.
    /// </summary>
    public void Kill()
    {
        _stopped = true;
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
                _ = _process.WaitForExit(TimeSpan.FromSeconds(10));
            }
        }
        catch (InvalidOperationException)
        {
            // Already gone.
        }
    }

    /// <summary>
    /// Stops the server: killed at once when it never answered or the case failed, else stopped gracefully.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (!_started || TestContext.Current.TestState?.Result is TestResult.Failed)
        {
            Kill();
        }
        else
        {
            await StopAsync(CancellationToken.None);
        }

        _process.Dispose();
    }

    private static async Task SignalTermAsync(int pid, CancellationToken cancel)
    {
        ProcessStartInfo psi = new("/bin/sh") { UseShellExecute = false, RedirectStandardError = true };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("kill -s TERM -- " + pid.ToString(CultureInfo.InvariantCulture) + " 2>/dev/null; exit 0");
        psi.Environment.Clear();
        psi.Environment["PATH"] = HarnessHome.ExplicitPath;
        using Process kill = Process.Start(psi)!;
        await kill.WaitForExitAsync(cancel).WaitAsync(TimeSpan.FromSeconds(10), TimeProvider.System, cancel);
    }

    /// <summary>
    /// Waits until <c>GET /api/info</c> answers with a version; fails the case when the server exits first or does not
    /// answer within 60 s.
    /// </summary>
    public async Task WaitUntilAnsweringAsync(CancellationToken cancel)
    {
        long start = TimeProvider.System.GetTimestamp();
        while (true)
        {
            if (_process.HasExited)
            {
                Assert.Fail("opencode serve exited with " + _process.ExitCode.ToString(CultureInfo.InvariantCulture) + " before /api/info answered:\n" + Output);
            }

            (int status, string? version) = await InfoAsync(withPassword: true, cancel);
            if (status is 200 && version is { Length: > 0 })
            {
                _started = true;
                return;
            }

            if (TimeProvider.System.GetElapsedTime(start) > _startLimit)
            {
                Assert.Fail("opencode serve did not answer /api/info within " + _startLimit.TotalSeconds.ToString(CultureInfo.InvariantCulture) + " s:\n" + Output);
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250), TimeProvider.System, cancel);
        }
    }

    private void Append(string? line)
    {
        if (line is null)
        {
            return;
        }

        lock (_output)
        {
            _ = _output.AppendLine(line);
        }
    }
}
