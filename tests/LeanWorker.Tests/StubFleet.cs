using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// A loopback stub of the lean-worker fleet server (the oc2-orch API surface the watchdog talks
/// to): the <see cref="Answer"/> func maps (method, path) to a status and body — every other route
/// answers 404 <c>{}</c>. Every call is recorded with its Authorization header.
/// </summary>
internal sealed class StubFleet : IDisposable
{
    /// <summary>
    /// One request as the server saw it; <c>Body</c> null when the request had none.
    /// </summary>
    internal sealed record Call(string Method, string Path, string? Body, string? Authorization);

    private readonly HttpListener _listener = new();
    private readonly Task _loop;

    public StubFleet()
    {
        using TcpListener probe = new(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        Url = "http://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture);
        _listener.Prefixes.Add(Url + "/");
        _listener.Start();
        _loop = Task.Run(async () =>
        {
            while (_listener.IsListening)
            {
                try
                {
                    Serve(await _listener.GetContextAsync());
                }
                catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException)
                {
                    return;
                }
            }
        }, TestContext.Current.CancellationToken);
    }

    public string Url { get; }

    public List<Call> Calls { get; } = [];

    /// <summary>
    /// (method, path) → (status, body); null: every route answers 404.
    /// </summary>
    public Func<string, string, (int Status, string Body)>? Answer { get; set; }

    private void Serve(HttpListenerContext ctx)
    {
        string method = ctx.Request.HttpMethod;
        string path = ctx.Request.Url!.AbsolutePath;
        string? body = null;
        if (ctx.Request.HasEntityBody)
        {
            using StreamReader reader = new(ctx.Request.InputStream, Encoding.UTF8);
            body = reader.ReadToEnd();
        }
        lock (Calls)
        {
            Calls.Add(new Call(method, path, body, ctx.Request.Headers["Authorization"]));
        }

        (int status, string payload) = Answer?.Invoke(method, path) ?? (404, "{}");
        byte[] bytes = Encoding.UTF8.GetBytes(payload);
        ctx.Response.StatusCode = status;
        if (status is 204 or 304)
        {
            // A body-less status: no content headers, nothing written.
            ctx.Response.OutputStream.Close();
            return;
        }

        ctx.Response.ContentType = "application/json";
        ctx.Response.ContentLength64 = bytes.Length;
        ctx.Response.OutputStream.Write(bytes);
        ctx.Response.OutputStream.Close();
    }

    public void Dispose()
    {
        try
        {
            _listener.Stop();
            _listener.Close();
        }
        catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException)
        {
            // A stub that already lost its socket must not fail the test that finished.
        }

        _ = _loop;
    }
}
