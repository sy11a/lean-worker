namespace LeanWorker;

/// <summary>
/// A launch that cannot go on: <see cref="Program"/> prints the message and exits 2. <see cref="LaunchRefusedException"/> is
/// the one kind with its own exit code.
/// </summary>
internal class LaunchException(string message) : Exception(message);
