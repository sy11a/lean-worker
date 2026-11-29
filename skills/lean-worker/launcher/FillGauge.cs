namespace LeanWorker;

/// <summary>
/// The fill of one session, step by step (spec C1, C6). A step with numbers sets the fill and resets the streak;
/// a step without numbers (no tokens, or all zero) keeps the last fill, marks it stale and extends the streak.
/// The highest fill and the longest streak are kept for the run's record. Thread-safe: the stream thread feeds it
/// while the status writer reads it. Recording only: nothing ends a run on it yet (slice P6).
/// </summary>
internal sealed class FillGauge(ModelLimit limit, string model, double line)
{
    private readonly object _gate = new();
    private FillResult? _last;
    private Fill? _max;
    private bool _stale;
    private int _noUsageSteps;
    private int _noUsageStepsMax;

    /// <summary>
    /// The gauge of a launch of "<paramref name="provider"/>/<paramref name="model"/>" (the model id, an alias
    /// already resolved), its limit resolved once before the worker starts (spec C1): for the opencode runtime the
    /// <c>limit</c> of the model's entry in the user's opencode provider block, then the <c>window</c> of its
    /// <c>context-line.json</c> entry; for claude the window only. Throws <see cref="LaunchException"/> (exit 2)
    /// for an invalid <c>context-line.json</c> (C3) and for an unknown limit (C5).
    /// </summary>
    public static FillGauge ForLaunch(string runtimeName, string provider, string model)
    {
        ContextLine line = ContextLine.Load(ConfigDir.FromEnvironment());
        string key = provider + "/" + model;
        ModelLimit? runtimeLimit = runtimeName is "opencode" ? ModelLimits.FromV1ProviderBlock(OpencodeRuntime.UserModelEntry(provider, model)) : null;
        ContextLineResolution resolved = line.Resolve(key);
        ModelLimit limit = ModelLimits.Resolve(runtimeLimit, resolved);
        if (!limit.IsKnown)
        {
            throw new LaunchException($"{ContextFill.UnknownLimitMessage(key)}: add a window entry to {ContextLine.FileName} (see lean-worker context-line)");
        }

        return new FillGauge(limit, key, resolved.Line);
    }

    public ModelLimit Limit { get; } = limit;

    public string Model { get; } = model;

    /// <summary>
    /// The run's line (<c>context-line.json</c>), recorded with each fill.
    /// </summary>
    public double Line { get; } = line;

    /// <summary>
    /// Takes one finished step's tokens (null when the step had no token numbers) and returns the new reading.
    /// </summary>
    public FillReading Step(StepTokens? tokens)
    {
        lock (_gate)
        {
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
