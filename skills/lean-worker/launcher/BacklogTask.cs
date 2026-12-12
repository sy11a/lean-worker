namespace LeanWorker;

/// <summary>
/// A task as an adapter reads it: its id, its text (the worker's input), its triage class, the labels it carries
/// and the scope it declares.
/// </summary>
internal sealed record BacklogTask(string Id, string Text, string? Class, IReadOnlyList<string> Labels, string? Scope);
