namespace LeanWorker;

/// <summary>
/// What <see cref="ClaudeTranscriptFill.Last(string)"/> found (spec C4): the last counted call's
/// <paramref name="Tokens"/> (null when no call follows the last compaction, or the transcript has none), the
/// <paramref name="Model"/> id of the last counted call (no provider prefix; with no call since the compaction, the
/// last call's before it, for the window only; null when there is none), the calls since the last compaction (or in
/// the whole transcript), whether a compaction boundary was seen, its <c>preTokens</c>/<c>postTokens</c>
/// (information only), and the lines skipped as unreadable.
/// </summary>
internal sealed record TranscriptFill(StepTokens? Tokens, string? Model, long StepsSinceCompaction, bool Compacted,
    long? CompactedBefore, long? CompactedAfter, long SkippedLines);
