namespace LeanWorker;

/// <summary>
/// The fill of one session, step by step (spec C1, C6). A step with numbers sets the fill and resets the streak;
/// a step without numbers (no tokens, or all zero) keeps the last fill, marks it stale and extends the streak.
/// The highest fill and the longest streak are kept for the run's record. Thread-safe: the stream thread feeds it
/// while the status writer reads it. The gauge only records: the meter reads its streak
/// (<see cref="Meter.StopForNoUsage"/>) and the launcher ends the run as <c>no-usage</c>.
/// </summary>
internal sealed class FillGauge(ModelLimit limit, string model, double line)
{
    private readonly object _gate = new();
    private FillResult? _last;
    private Fill? _max;
    private bool _stale;
    private int _noUsageSteps;
    private int _noUsageStepsMax;
    private long _steps;

    /// <summary>
    /// The number of steps taken so far (with numbers or without): the status writer compares it to see that a
    /// step changed the reading, a step without numbers included (it carries no usage).
    /// </summary>
    public long Steps => Interlocked.Read(ref _steps);

    /// <summary>
    /// The gauge of a launch of "<paramref name="provider"/>/<paramref name="model"/>" (the model id, an alias
    /// already resolved), its limit resolved once before the worker starts (spec C1): for the opencode runtime the
    /// <c>limit</c> of the model's entry in the user's opencode provider block, then the <c>window</c> of its
    /// <c>context-line.json</c> entry, then the context window the shipped price book declares for it
    /// (<see cref="PriceBook.ShippedWindows"/>); for claude the window only. Throws <see cref="LaunchException"/>
    /// (exit 2) for an invalid <c>context-line.json</c> (C3) and for an unknown limit (C5).
    /// </summary>
    public static FillGauge ForLaunch(string runtimeName, string provider, string model) =>
        ForLaunch(ContextLine.Load(ConfigDir.FromEnvironment()), runtimeName, provider, model);

    /// <summary>
    /// <see cref="ForLaunch(string, string, string)"/> with <paramref name="line"/> already loaded (C3 checked).
    /// Throws <see cref="LaunchException"/> (exit 2) for an unknown limit (C5).
    /// </summary>
    public static FillGauge ForLaunch(ContextLine line, string runtimeName, string provider, string model)
    {
        string key = Key(provider, model);
        ContextLineResolution resolved = line.Resolve(key);
        ModelLimit limit = LimitFor(resolved, runtimeName, provider, model);
        if (!limit.IsKnown)
        {
            throw UnknownLimit(key);
        }

        return new FillGauge(limit, key, resolved.Line);
    }

    /// <summary>
    /// The context limit of a launch of "<paramref name="provider"/>/<paramref name="model"/>" (the model id) under
    /// <paramref name="runtimeName"/>: what <see cref="ForLaunch(ContextLine, string, string, string)"/> resolves,
    /// without throwing (a model chain skips a model whose limit is unknown).
    /// </summary>
    public static ModelLimit LimitFor(ContextLine line, string runtimeName, string provider, string model) =>
        LimitFor(line.Resolve(Key(provider, model)), runtimeName, provider, model);

    /// <summary>
    /// The key a launch's limit and line are looked up under: the provider the run launches with and the model id.
    /// </summary>
    public static string Key(string provider, string model) => provider + "/" + model;

    /// <summary>
    /// The C5 refusal of a launch of <paramref name="key"/> (exit 2).
    /// </summary>
    public static LaunchException UnknownLimit(string key) =>
        new($"{ContextFill.UnknownLimitMessage(key)}: add a window entry to {ContextLine.FileName} (see lean-worker context-line)");

    /// <summary>
    /// The precedence: the runtime's limit (the server's or the opencode config's), then the model's
    /// context-line.json window, then the context window the shipped price book declares for the model
    /// (a pay-per-token provider's entry carries the upstream limits it preserves), then unknown.
    /// </summary>
    private static ModelLimit LimitFor(ContextLineResolution resolved, string runtimeName, string provider, string model)
    {
        ModelLimit? runtimeLimit = runtimeName is "opencode" ? ModelLimits.FromV1ProviderBlock(OpencodeRuntime.UserModelEntry(provider, model)) : null;
        ModelLimit limit = ModelLimits.Resolve(runtimeLimit, resolved);
        return limit.IsKnown || !PriceBook.ShippedWindows().TryGetValue(Key(provider, model), out long window) ? limit
            : new ModelLimit(Input: null, window, "prices.json window (shipped)");
    }

    public ModelLimit Limit { get; } = limit;

    public string Model { get; } = model;

    /// <summary>
    /// The run's line (<c>context-line.json</c>), recorded with each fill.
    /// </summary>
    public double Line { get; } = line;

    /// <summary>
    /// Takes one finished step's tokens (null when the step had no <c>tokens</c>/<c>usage</c>) and returns the new
    /// reading. A null step and an empty one (<see cref="StepTokens.IsEmpty"/>: no field a positive number) extend
    /// the streak; any other resets it.
    /// </summary>
    public FillReading Step(StepTokens? tokens)
    {
        lock (_gate)
        {
            _ = Interlocked.Increment(ref _steps);
            if (tokens is null or { IsEmpty: true })
            {
                _stale = true;
                if (_noUsageSteps < int.MaxValue)
                {
                    _noUsageSteps++;
                }

                _noUsageStepsMax = Math.Max(_noUsageStepsMax, _noUsageSteps);
            }
            else
            {
                _last = ContextFill.Compute(tokens, Limit, Model);
                if (_last.Fill is { } fill && (_max is null || fill.Share > _max.Share))
                {
                    _max = fill;
                }

                _stale = false;
                _noUsageSteps = 0;
            }

            return Snapshot();
        }
    }

    /// <summary>
    /// The current reading.
    /// </summary>
    public FillReading Reading
    {
        get
        {
            lock (_gate)
            {
                return Snapshot();
            }
        }
    }

    public FillResult? Last => Reading.Last;

    public bool Stale => Reading.Stale;

    public int NoUsageSteps => Reading.NoUsageSteps;

    public bool NoUsageRun => Reading.NoUsageRun;

    private FillReading Snapshot() => new(_last, _stale, _noUsageSteps, _noUsageSteps >= NoUsageRule.Steps, _max, _noUsageStepsMax);
}
