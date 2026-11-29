namespace LeanWorker;

/// <summary>
/// One validated model entry of a <c>context-line.json</c> file; every field is optional.
/// </summary>
internal sealed record ContextLineEntry(double? Line, long? Window, string? Reason, string? SignedBy, string? Date);
