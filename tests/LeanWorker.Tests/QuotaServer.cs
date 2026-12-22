using System.Net;
using System.Net.Sockets;
using System.Text;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// A loopback HTTP server answering quota requests with MiniMax quota bodies: the n-th request gets the n-th body,
/// every later one the last. A null body answers HTTP 500 (a failed read).
/// </summary>
internal sealed class QuotaServer : IAsyncDisposable
{
    private readonly HttpListener _listener = new();
    private readonly Task _loop;
    private readonly object _serving = new();
    private readonly List<string?> _authorizations = [];
    private bool _closed;
    private int _requests;

    public QuotaServer(params string?[] bodies)
    {
        using TcpListener probe = new(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        string portText = port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Url = "http://127.0.0.1:" + portText + "/quota";
        _listener.Prefixes.Add("http://127.0.0.1:" + portText + "/");
        _listener.Start();
        byte[]?[] answers = [.. bodies.Select(b => b is null ? null : Encoding.UTF8.GetBytes(b))];
        _loop = Task.Run(async () =>
        {
            while (_listener.IsListening)
            {
                try
                {
                    HttpListenerContext ctx = await _listener.GetContextAsync();
                    int n = Interlocked.Increment(ref _requests);
                    lock (_authorizations)
                    {
                        _authorizations.Add(ctx.Request.Headers["Authorization"]);
                    }

                    Answer(ctx, answers[Math.Min(n, answers.Length) - 1]);
                }
                catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException)
                {
                    return;
                }
            }
        }, TestContext.Current.CancellationToken);
    }

    public string Url { get; }

    /// <summary>
    /// The number of requests received so far (incremented before the answer is written).
    /// </summary>
    public int Requests => Volatile.Read(ref _requests);

    /// <summary>
    /// The Authorization header of each request received so far, in arrival order (one entry per request).
    /// </summary>
    public IReadOnlyList<string?> Authorizations
    {
        get
        {
            lock (_authorizations)
            {
                return [.. _authorizations];
            }
        }
    }

    /// <summary>
    /// A MiniMax quota body whose "general" model has <paramref name="remainingPercent"/> left in both windows.
    /// </summary>
    public static string Minimax(int remainingPercent)
    {
        return """
        {"model_remains":[{"model_name":"general","start_time":1790712000000,"end_time":1790730000000,
          "current_interval_remaining_percent":@P@,"current_weekly_remaining_percent":@P@}],
         "base_resp":{"status_code":0}}
        """.Replace("@P@", remainingPercent.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    /// <summary>
    /// A MiniMax quota body by USED percent of the 5h and the weekly window, with each window's reset time in Unix
    /// milliseconds (0: the adapter has none).
    /// </summary>
    public static string MinimaxUsed(int fiveHour, int weekly, long fiveHourReset = 0, long weeklyReset = 0)
    {
        return string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $$$"""{"model_remains":[{"model_name":"general","start_time":0,"end_time":{{{fiveHourReset}}},"weekly_end_time":{{{weeklyReset}}},"current_interval_remaining_percent":{{{100 - fiveHour}}},"current_weekly_remaining_percent":{{{100 - weekly}}}}],"base_resp":{"status_code":0}}""");
    }

    public async ValueTask DisposeAsync()
    {
        lock (_serving)
        {
            _closed = true;
            _listener.Close();
        }

        await _loop.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    // One response at a time and never while the listener closes: Close() also closes responses, and doing that while
    // one is written can end the test process (issue #360).
    private void Answer(HttpListenerContext context, byte[]? bytes)
    {
        lock (_serving)
        {
            if (_closed)
            {
                return;
            }

            // No idle keep-alive connection is left reading when the listener closes (#360).
            context.Response.KeepAlive = false;
            context.Response.ContentType = "application/json";
            if (bytes is null)
            {
                context.Response.StatusCode = (int)HttpStatusCode.InternalServerError;
            }
            else
            {
                context.Response.OutputStream.Write(bytes);
            }

            context.Response.Close();
        }
    }
}
