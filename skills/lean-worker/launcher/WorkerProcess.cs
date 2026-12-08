// WorkerProcess: starts the worker process, feeds it the task on stdin, meters its stdout line by line, copies
// its stderr, and stops it at the timeout or when the meter asks (the hard cap). Split out of Launcher.

using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace LeanWorker;

internal static class WorkerProcess
{
    /// <summary>
    /// Runs the worker, handing every stdout line to onLine; onLine returns true to stop the worker (hard cap).
    /// The exit code is the process's own, also after a timeout kill (<see cref="Launcher.RunWorkerAsync"/> maps that to -1).
    /// The worker leads a process group of its own (see <see cref="Prepared.Group"/>), and that group is
    /// signalled after the worker exits: the processes it leaves behind are reparented to init then and
    /// out of a tree kill's reach (issue #116). <paramref name="live"/> (the run's status file, when
    /// there is one) records the worker's pid and group once it runs, before the first stdout line.
    /// Once the stream is done, <see cref="Prepared.FirstStop"/> holds why the stream thread first stopped the
    /// worker (onLine asked for it, or metering failed); later stops change nothing (the worker is killed once, by
    /// the first, and the first keeps its reason).
    /// </summary>
    internal static async Task<(int ExitCode, bool TimedOut, bool CapKilled)> RunAsync(Prepared prep, string stdin,
        string streamPath, string stderrPath, int timeoutMinutes, Func<string, bool> record, Func<string, bool> onLine,
        RunStatus? live = null, V2Drive? v2 = null)
    {
        ProcessStartInfo psi = StartInfo(prep);
        // #116: the launcher becomes its descendants' subreaper before the worker starts, so the worker's
        // orphaned children are reparented here when it exits (a child that left the group is out of the group
        // kill's reach, and free to race the worktree decision otherwise). Its own children are snapshotted so
        // the sweep never kills them. Off Linux, or when prctl fails, both are no-ops and the group kill alone
        // remains — the fallback.
        IReadOnlySet<int>? childrenBefore = Subreaper.Arm() ? Subreaper.Children() : null;
        using Process p = Process.Start(psi) ?? throw new LaunchException($"could not start {prep.Executable}");
        using CancellationTokenSource cts = new();
        MeterState state = new();
        RunOutputs outputs = new(state);
        await using ConfiguredAsyncDisposable outputsDisposal = outputs.ConfigureAwait(false);
        Task pumpTask;
        Task errDone;
        bool timedOut;
        bool fed = false;
        try
        {
            // Every step after the start is inside the try (the group resolve and the writers too): a failure here
            // stops a v2 session (N1, W5) and finishes the group like any later failure.
            await prep.ResolveGroupAsync(p.Id).ConfigureAwait(false);
            live?.WorkerStarted(p.Id, prep.Group);
            outputs.Open(streamPath, stderrPath);
            (pumpTask, errDone) = StartReading(p, outputs, state, record, onLine, stderrPath, cts.Token);
            fed = true;
            timedOut = v2 is null
                ? await FeedAndWaitAsync(p, stdin, timeoutMinutes).ConfigureAwait(false)
                : await FeedAndFollowAsync(p, stdin, timeoutMinutes, v2, state).ConfigureAwait(false);
        }
        catch (Exception) when (!fed && v2 is not null)
        {
            // Before the feed, FeedAndFollowAsync's own catch is not reached yet: the stop of N1 runs here.
            await StopAfterFailureAsync(new ClientProcess(p), v2, stopTried: false).ConfigureAwait(false);
            throw;
        }
        finally
        {
            await FinishWorkerEndAsync(prep, childrenBefore, p.Id).ConfigureAwait(false);
        }

        _ = await Task.WhenAny(Task.WhenAll(pumpTask, errDone), Task.Delay(TimeSpan.FromSeconds(30), TimeProvider.System, CancellationToken.None)).ConfigureAwait(false);
        lock (state.Gate) { state.Closed = true; }
        await cts.CancelAsync().ConfigureAwait(false);
        await pumpTask.ConfigureAwait(false);
        bool capKilled;
        lock (state.Gate) { (capKilled, prep.FirstStop) = (state.CapKilled, state.FirstStop); }
        return (p.ExitCode, timedOut, capKilled);
    }

    /// <summary>
    /// The end of the worker process, on every path out of <see cref="RunAsync"/>: the group it shared with the
    /// worker is signalled (issue #116), and the descendants the group kill cannot reach — they left the group,
    /// and the subreaper collected them at the worker's exit — are killed and reaped, still before the run
    /// decides what becomes of the worktree. The sweep is skipped when the subreaper could not be armed
    /// (off Linux, or prctl failed): the orphans went to init, and the group kill alone remains — the fallback.
    /// <paramref name="workerPid"/> is how the sweep tells the worker's escapees from any other child this
    /// process happens to host (by session, see <see cref="Subreaper.Sweep"/>).
    /// </summary>
    private static async Task FinishWorkerEndAsync(Prepared prep, IReadOnlySet<int>? childrenBefore, int workerPid)
    {
        // The worker has exited — or the launch failed before it could: whatever it left behind must not
        // hold the run. The finally of the caller: an exception from the group resolve, the writers, the
        // stdin write or the wait must not leave the group behind.
        await prep.FinishGroupAsync().ConfigureAwait(false);
        if (childrenBefore is null)
        {
            return;
        }

        _ = Subreaper.Sweep(childrenBefore, workerPid);
    }

    /// <summary>
    /// Starts metering the worker's stdout into the stream file and copying its stderr; returns the stdout pump and
    /// the stderr end.
    /// </summary>
    private static (Task Pump, Task ErrDone) StartReading(Process p, RunOutputs outputs, MeterState state, Func<string, bool> record,
        Func<string, bool> onLine, string stderrPath, CancellationToken token)
    {
        StreamWriter stream = outputs.StreamFile ?? throw new InvalidOperationException("the outputs are not open");
        StreamWriter stderr = outputs.StderrFile ?? throw new InvalidOperationException("the outputs are not open");
        TaskCompletionSource errDone = new();
        Task pumpTask = PumpStdoutAsync(p.StandardOutput, line => TryMeter(state, stream, record, onLine, line),
            ex => FailClosed(state, stderrPath, ex), reason => StopOnce(state, p, reason), token);
        p.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null)
            {
                _ = errDone.TrySetResult();
            }
            else
            {
                lock (state.Gate) { if (!state.Closed) { stderr.WriteLine(e.Data); } }
            }
        };
        p.BeginErrorReadLine();
        return (pumpTask, errDone.Task);
    }

    private sealed class MeterState
    {
        public readonly object Gate = new();
        public bool Closed;
        public bool CapKilled;
        public WorkerStop? FirstStop;
    }

    /// <summary>
    /// The run's two output files (the metered stream, the worker's stderr), opened inside the run's try and closed at
    /// its end on every path, a failure included; closing marks the meter closed first, so no line is written after.
    /// </summary>
    private sealed class RunOutputs(MeterState state) : IAsyncDisposable
    {
        public StreamWriter? StreamFile { get; private set; }

        public StreamWriter? StderrFile { get; private set; }

        public void Open(string streamPath, string stderrPath)
        {
            StreamFile = new StreamWriter(streamPath, append: false, Json.Utf8);
            StderrFile = new StreamWriter(stderrPath, append: false, Json.Utf8);
        }

        public async ValueTask DisposeAsync()
        {
            lock (state.Gate) { state.Closed = true; }
            if (StderrFile is not null)
            {
                await StderrFile.DisposeAsync().ConfigureAwait(false);
            }

            if (StreamFile is not null)
            {
                await StreamFile.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// The one kill of the stream thread's stops: the first keeps its reason and kills the worker; later stops
    /// (a line metered after the kill can ask again) change nothing.
    /// </summary>
    private static void StopOnce(MeterState state, Process p, WorkerStop reason)
    {
        lock (state.Gate)
        {
            if (!state.CapKilled)
            {
                state.CapKilled = true;
                state.FirstStop = reason;
                KillQuietly(p);
            }
        }
    }

    /// <summary>
    /// Reads the worker's stdout line by line and meters every line via the supplied callback; a true return from
    /// meter (<see cref="WorkerStop.Meter"/>), or a caught launch-failure exception from meter
    /// (<see cref="WorkerStop.MeteringFailure"/>), triggers stop (which sets the cap-killed flag and kills the
    /// worker) but every subsequent line is still metered until the stream closes or cancellation ends the loop
    /// normally. An uncaught exception calls stop from the finally (a metering failure) and propagates to the caller.
    /// </summary>
    private static async Task PumpStdoutAsync(TextReader stdout, Func<string, bool> meter, Action<Exception> failClosed, Action<WorkerStop> stop, CancellationToken token)
    {
        bool completed = false;
        try
        {
            while (true)
            {
                string? line;
                try
                {
                    line = await stdout.ReadLineAsync(token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    break;
                }
                if (line is null)
                {
                    break;
                }
                WorkerStop? stopLine = null;
                try
                {
                    if (meter(line))
                    {
                        stopLine = WorkerStop.Meter;
                    }
                }
                catch (Exception ex) when (ex is LaunchException or System.Text.Json.JsonException or FormatException or OverflowException
                                               or IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    failClosed(ex);
                    stopLine = WorkerStop.MeteringFailure;
                }
                if (stopLine is { } reason)
                {
                    stop(reason);
                }
            }
            completed = true;
        }
        finally
        {
            if (!completed)
            {
                stop(WorkerStop.MeteringFailure);
            }
        }
    }

    internal static ProcessStartInfo StartInfo(Prepared prep)
    {
        // The worker's working directory is the workspace root resolved from the task (see
        // Workspace.ResolveAsync); the launcher's own cwd is only a fallback for hand-built specs,
        // so a wrong directory the launcher was typed into cannot become the worker's project.
        string cwd = prep.WorkingDirectory ?? Directory.GetCurrentDirectory();
        ProcessStartInfo psi = new()
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardOutputEncoding = Json.Utf8,
            StandardErrorEncoding = Json.Utf8,
            FileName = prep.Executable,
            WorkingDirectory = cwd,
        };
        foreach (string arg in prep.Args)
        {
            psi.ArgumentList.Add(arg);
        }
        foreach ((string? k, string? v) in prep.Env)
        {
            if (v is null)
            {
                _ = psi.Environment.Remove(k);
            }
            else
            {
                psi.Environment[k] = v;
            }
        }
        // opencode reads its project dir from the inherited PWD env var, so pin it to the worker's
        // working directory (the workspace root the task's location resolves to)
        psi.Environment["PWD"] = cwd;
        _ = psi.Environment.Remove("OLDPWD");
        // The worker leads a process group of its own, so the processes it leaves behind can be
        // signalled after it exits (issue #116).
        prep.ApplyGroup(psi);
        return psi;
    }

    // The kill the timeout and cap paths use (the worker's whole process tree, quietly). On a
    // process that has already exited (or been disposed) the kill is a caught no-op.
    private static void KillQuietly(Process p)
    {
        try { p.Kill(entireProcessTree: true); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    private static async Task<bool> WaitForExitAsync(Process p, int timeoutMinutes)
    {
        bool timedOut = !p.WaitForExit(TimeSpan.FromMinutes(timeoutMinutes));
        if (timedOut)
        {
            KillQuietly(p);
            await p.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        }
        return timedOut;
    }

    /// <summary>
    /// v1: the task on the worker's stdin, then the wait for its exit.
    /// </summary>
    private static async Task<bool> FeedAndWaitAsync(Process p, string stdin, int timeoutMinutes)
    {
        await p.StandardInput.WriteAsync(stdin).ConfigureAwait(false);
        p.StandardInput.Close();
        return await WaitForExitAsync(p, timeoutMinutes).ConfigureAwait(false);
    }

    /// <summary>
    /// v2: the task on the client's stdin (a client that exited before it read its prompt is not an error here: the
    /// wait sees its exit, <see cref="V2Drive.ClientExited"/>), then the wait for the session, then the stop unless the
    /// session ended with its own outcome, then the client's exit.
    /// <para>
    /// N1, enforced here and only here: <b>every end of a v2 run other than the session's own outcome stops the
    /// session</b> (<see cref="V2Drive.Stop"/>: the interrupt, then V2Stop's confirm, so a session still running is
    /// recorded StillRunning and the run is never a success). That is the follower's own crashed (the server lost for
    /// the reconnect window, a restart that cut the session, the session gone, the client's exit), a metering failure,
    /// a cap, the timeout, and a launcher failure on the way (the stdin write, the wait, the stop itself), which is
    /// stopped before the caller's finally signals the client's group (W5): a SIGKILL alone would leave the session
    /// running (L3). Should that stop fail too, the bare interrupt is the fallback (a stop that already threw is not run a
    /// second time). A failure before the feed (the group resolve, the writers) is stopped by <see cref="RunAsync"/>'s catch.
    /// The budget cap's final turn (W2, <see cref="V2Drive.FinalTurn"/>) is closed before any stop (its lock and steer
    /// settle first), and once it started the stop runs also after the session's own end.
    /// </para>
    /// <para>
    /// Outside N1: a launcher killed by a signal (SIGTERM, SIGINT, SIGHUP; <see cref="StatusSignals"/> only records them)
    /// does not stop the session, which runs on with no cap. The same gap as v1, tracked by #121.
    /// </para>
    /// </summary>
    private static async Task<bool> FeedAndFollowAsync(Process p, string stdin, int timeoutMinutes, V2Drive v2, MeterState state)
    {
        ClientProcess client = new(p);
        bool stopped = false;
        bool stopTried = false;
        try
        {
            try
            {
                await p.StandardInput.WriteAsync(stdin).ConfigureAwait(false);
                p.StandardInput.Close();
            }
            catch (IOException)
            {
                // The pipe is closed: the client has exited.
            }

            (bool timedOut, string? why) = await WaitForSessionAsync(client, timeoutMinutes, v2).ConfigureAwait(false);
            MarkStop(v2, state);
            bool finalTurn = false;
            if (v2.FinalTurn is { } turn)
            {
                // W2: closed first (a cap reached from now on sends nothing), the lock and the steer under way settle
                // (each call is time-limited), so no steer reaches the session after the stop below; a turn that started
                // stops the session whatever way it ended (step 5).
                await turn.CloseAsync().ConfigureAwait(false);
                finalTurn = turn.Started;
            }

            if (why is not null || !v2.EndedOnItsOwn || finalTurn)
            {
                // Set before the stop: a stop that throws is not run a second time, the catch goes to the bare interrupt.
                stopTried = true;
                await v2.Stop(client, why ?? (finalTurn ? "the budget cap's final turn ended" : "the run ended without the session's own end")).ConfigureAwait(false);
            }

            stopped = true;
            await ClientExitAsync(p, client).ConfigureAwait(false);

            // A cap reached during the stop or the client's grace (the last step.ended after the interrupt) is the run's stop too.
            MarkStop(v2, state);
            return timedOut;
        }
        catch (Exception) when (!stopped)
        {
            await StopAfterFailureAsync(client, v2, stopTried).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// The stop of a launcher failure on the way (N1); never throws: a stop that fails falls back to the bare interrupt,
    /// and a stop that already failed (<paramref name="stopTried"/>) is not run again, only the bare interrupt is.
    /// </summary>
    private static async Task StopAfterFailureAsync(ClientProcess client, V2Drive v2, bool stopTried)
    {
        // W2: no lock or steer after this point, and the one under way settles before the stop (CloseAsync never throws).
        if (v2.FinalTurn is { } turn)
        {
            await turn.CloseAsync().ConfigureAwait(false);
        }

        if (v2.EndedOnItsOwn && v2.FinalTurn is not { Started: true })
        {
            return;
        }

        if (stopTried)
        {
            await v2.Interrupt().ConfigureAwait(false);
            return;
        }

        try
        {
            await v2.Stop(client, "launcher failure").ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not AccessViolationException and not StackOverflowException)
        {
            // Best effort: the caller rethrows the original failure, whatever this one was.
            await v2.Interrupt().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// A cap or a metering failure the follower asked for is the run's stop, whichever side finished first (v1: StopOnce).
    /// </summary>
    private static void MarkStop(V2Drive v2, MeterState state)
    {
        if (v2.Reason is not { } stop)
        {
            return;
        }

        lock (state.Gate)
        {
            state.CapKilled = true;
            state.FirstStop ??= stop;
        }
    }

    /// <summary>
    /// After the session's end (or its stop): the client gets <see cref="V2Drive.ClientGrace"/> to exit on its own, then
    /// a SIGTERM, and a SIGKILL only if that does not end it either.
    /// </summary>
    private static async Task ClientExitAsync(Process p, ClientProcess client)
    {
        if (!client.HasExited && !await ExitsWithinAsync(p, V2Drive.ClientGrace).ConfigureAwait(false))
        {
            client.Terminate();
            if (!await ExitsWithinAsync(p, V2Stop.TermWait).ConfigureAwait(false))
            {
                KillQuietly(p);
            }
        }

        await p.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// The v2 wait (spec L1-L4, W5): the run goes on until the session ends. A client that exits first ends it only
    /// when its session is not running (<see cref="V2Drive.ClientExited"/>: crashed); a session that runs is followed
    /// on (L3). Returns whether the timeout ended the wait, and why a stop is due (the timeout, or a stop the follower
    /// asked for), or null when the session's end (its own, or the follower's crashed) came first.
    /// </summary>
    private static async Task<(bool TimedOut, string? Why)> WaitForSessionAsync(ClientProcess client, int timeoutMinutes, V2Drive v2)
    {
        bool timedOut = false;
        string? why = null;
        using (CancellationTokenSource waits = CancellationTokenSource.CreateLinkedTokenSource(v2.Requested))
        {
            try
            {
                await WaitEndOrClientAsync(client, TimeSpan.FromMinutes(timeoutMinutes), v2, waits.Token).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                timedOut = true;
                why = "timeout";
            }
            catch (OperationCanceledException) when (v2.Reason is { } reason)
            {
                why = reason is WorkerStop.MeteringFailure ? "metering failure" : "budget or no-usage";
            }
            finally
            {
                // The wait on the session's end (and the client's exit), when the timeout or a stop ended it first.
                await waits.CancelAsync().ConfigureAwait(false);
            }
        }

        return (timedOut, why);
    }

    /// <summary>
    /// Waits for the session's end within <paramref name="timeout"/> (a <see cref="TimeoutException"/> after it). The
    /// client's exit is raced against it: an exit asks <see cref="V2Drive.ClientExited"/>, which either ends the run
    /// (the session's end is then set) or lets the wait go on for the end alone.
    /// </summary>
    private static async Task WaitEndOrClientAsync(ClientProcess client, TimeSpan timeout, V2Drive v2, CancellationToken cancellationToken)
    {
        long start = TimeProvider.System.GetTimestamp();
        Task ended = v2.WaitSessionEnded(cancellationToken);
        Task<int> exited = client.ExitedAsync(cancellationToken);
        Task first = await Task.WhenAny(ended, exited).WaitAsync(timeout, TimeProvider.System, cancellationToken).ConfigureAwait(false);
        if (first == exited && !ended.IsCompleted && exited.IsCompletedSuccessfully)
        {
            _ = await v2.ClientExited(await exited.ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
        }

        TimeSpan left = timeout - TimeProvider.System.GetElapsedTime(start);
        await ended.WaitAsync(left > TimeSpan.Zero ? left : TimeSpan.Zero, TimeProvider.System, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<bool> ExitsWithinAsync(Process p, TimeSpan timeout)
    {
        using CancellationTokenSource wait = new(timeout, TimeProvider.System);
        try
        {
            await p.WaitForExitAsync(wait.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return p.HasExited;
        }
    }

    private static bool TryMeter(MeterState state, StreamWriter stream, Func<string, bool> record, Func<string, bool> onLine, string data)
    {
        lock (state.Gate) { if (state.Closed) { return false; } if (record(data)) { stream.WriteLine(data); stream.Flush(); } }
        return onLine(data);
    }

    private static void FailClosed(MeterState state, string stderrPath, Exception ex)
    {
        lock (state.Gate)
        {
            if (!state.Closed)
            {
                File.AppendAllText(stderrPath + ".launcher", $"metering failed, worker stopped: {ex}{Environment.NewLine}");
            }
        }
    }
}
