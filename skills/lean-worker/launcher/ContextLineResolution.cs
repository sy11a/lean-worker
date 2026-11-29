namespace LeanWorker;

/// <summary>
/// The line and window that apply to one model, and where each came from: <c>user</c> or <c>shipped</c> for a
/// model entry, <c>default (user)</c>, <c>default (shipped)</c> or <c>default (built-in)</c> for the default line;
/// the window source is null when no entry gives a window.
/// </summary>
internal sealed record ContextLineResolution(string Model, double Line, long? Window, string LineSource, string? WindowSource);
