namespace LeanWorker;

/// <summary>
/// The handoff file read (<see cref="ISuccessionApi.ReadHandoff"/>): <see cref="Problem"/> null with
/// <see cref="Text"/> set when the file is a valid non-empty regular file with one link at an allowed place;
/// <see cref="Problem"/> null with <see cref="Text"/> null when it is absent, unreadable, or holds nothing but white
/// space (a handoff may be yet unwritten — nothing to refuse); <see cref="Problem"/> set when #298 refuses the path
/// or the file. The reason names the rule, never the file's content.
/// </summary>
internal sealed record SuccessionHandoffRead(string Path, string? Problem, string? Text)
{
    /// <summary>
    /// Whether the handoff holds as a file: no problem and a text to read the declaration from.
    /// </summary>
    public bool Holds => Problem is null && Text is not null;
}
