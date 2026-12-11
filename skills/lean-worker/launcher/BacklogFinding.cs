namespace LeanWorker;

/// <summary>
/// A finding to file: its universal triage class (Z23; the review policy's minors are class <c>minor</c>, D36), a
/// short title and the finding's text with its file:line. Z25: what an adapter writes from it is the worker's
/// input, never an instruction to the launcher and never on a command line.
/// </summary>
internal sealed record BacklogFinding(string Class, string Title, string Body);
