namespace LeanWorker;

/// <summary>
/// A model's entry after the user file is laid over the shipped one, with the file each of its line and window
/// came from (<see cref="ContextLine.Shipped"/> or <see cref="ContextLine.User"/>; null when the field is absent).
/// The reason, signer and date travel with the line.
/// </summary>
internal sealed record ContextLineModel(ContextLineEntry Entry, string? LineSource, string? WindowSource);
