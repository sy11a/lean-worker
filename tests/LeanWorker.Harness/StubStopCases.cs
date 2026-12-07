using System.Text;
using Xunit;

namespace LeanWorker.Harness;

/// <summary>
/// Issue #360: the stub model's stop while it answers. No opencode binary is started.
/// </summary>
public sealed class StubStopCases
{
    private const int Rounds = 40;

    private static readonly TimeSpan _bound = TimeSpan.FromSeconds(60);

    /// <summary>
    /// The stub disposed while it writes a streamed answer, 40 times within 60 s, with the test process alive at the
    /// end. Odd rounds dispose once the response headers are in (and the answer says it closes its connection); even
    /// rounds dispose as soon as the stub has the request, so the client may get a whole, a cut or no answer.
    /// </summary>
    [Fact]
    public async Task Stub_disposed_while_it_streams_many_timesAsync()
    {
        using CancellationTokenSource bound = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        bound.CancelAfter(_bound);
        for (int round = 0; round < Rounds; round++)
        {
            await RoundAsync(afterHeaders: round % 2 is 1, bound.Token);
        }
    }

    private static async Task RoundAsync(bool afterHeaders, CancellationToken cancel)
    {
        await using StubModel stub = StubModel.Start();
        TaskCompletionSource<bool?> headers = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task answering = StreamAsync(new Uri(stub.BaseUrl, "/v1/chat/completions"), headers, cancel);
        if (afterHeaders)
        {
            Assert.True(await headers.Task.WaitAsync(cancel) is true, "the answer keeps its connection alive");
        }
        else
        {
            while (stub.Calls is 0 && !answering.IsCompleted)
            {
                cancel.ThrowIfCancellationRequested();
                await Task.Yield();
            }
        }

        await stub.DisposeAsync().AsTask().WaitAsync(cancel);

        await answering;
    }

    // One streamed request; headers gets whether the answer says it closes its connection (null: no answer came). A cut
    // answer is a transport failure and ends the request quietly; any other failure fails the case.
    private static async Task StreamAsync(Uri url, TaskCompletionSource<bool?> headers, CancellationToken cancel)
    {
        using HttpClient client = new();
        using HttpRequestMessage request = new(HttpMethod.Post, url);
        request.Content = new StringContent("""{"model":"stub","stream":true,"messages":[{"role":"user","content":"plain"}]}""", Encoding.UTF8, "application/json");
        try
        {
            using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel);
            _ = headers.TrySetResult(response.Headers.ConnectionClose);
            _ = await response.Content.ReadAsStringAsync(cancel);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            _ = headers.TrySetResult(null);
        }
    }
}
