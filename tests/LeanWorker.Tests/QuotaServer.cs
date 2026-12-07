using System.Net;
using System.Net.Sockets;
using System.Text;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// A loopback HTTP server answering every request with one MiniMax quota body.
/// </summary>
internal sealed class QuotaServer : IAsyncDisposable
{
    private readonly HttpListener _listener = new();
    private readonly Task _loop;
    private readonly object _serving = new();
    private bool _closed;
    private int _requests;

    public QuotaServer(string body)
    {
        using TcpListener probe = new(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        string portText = port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Url = "http://127.0.0.1:" + portText + "/quota";
        _listener.Prefixes.Add("http://127.0.0.1:" + portText + "/");
        _listener.Start();
        byte[] bytes = Encoding.UTF8.GetBytes(body);
        _loop = Task.Run(async () =>
        {
            while (_listener.IsListening)
            {
                try
                {
                    HttpListenerContext ctx = await _listener.GetContextAsync();
                    _ = Interlocked.Increment(ref _requests);
                    Answer(ctx, bytes);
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
    private void Answer(HttpListenerContext context, byte[] bytes)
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
            context.Response.OutputStream.Write(bytes);
            context.Response.Close();
        }
    }
}
