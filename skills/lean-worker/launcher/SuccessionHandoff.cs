// #298's safe-open rules for a handoff path (spec R7 signal 4, design §3.1), the reload plugin's handoffProblem
// (lean-worker-reload's handoffProblem and defaultReadHandoff) as the succeed verb reads it: absolute, no ".." part,
// no control characters, at most MaxPath characters, never in a refused place (/proc, /sys, /dev; the v2 home; the
// server's password file; the refused folders and files under the operator's homes), and — read back — a regular
// file with one link (a final symlink refused, as the plugin's O_NOFOLLOW open is), non-empty, at most MaxBytes
// bytes. Every refusal names the rule, never the file's content.

namespace LeanWorker;

internal static class SuccessionHandoff
{
    /// <summary>
    /// The longest metadata.handoff taken (the plugin's m10).
    /// </summary>
    public const int MaxPath = 4096;

    /// <summary>
    /// The most bytes of the handoff file read back (R3's non-empty check at the plugin's cap).
    /// </summary>
    public const int MaxBytes = 64 << 10;

    /// <summary>
    /// Where a handoff may never be, from the root down (#298 minor 5: /proc/self/environ holds the server's
    /// environment).
    /// </summary>
    public static readonly string[] RefusedRoots = ["/proc", "/sys", "/dev"];

    /// <summary>
    /// Folders under an operator home refused with everything inside them (#298; .local/state/lean-worker is the
    /// launcher's default state folder and holds the default password file).
    /// </summary>
    public static readonly string[] RefusedHomeFolders =
        [".ssh", ".gnupg", ".aws", ".docker", ".kube", ".config/gh", ".config/opencode", ".local/share/opencode", ".nuget", ".local/state/lean-worker"];

    /// <summary>
    /// Files under an operator home refused themselves (#298).
    /// </summary>
    public static readonly string[] RefusedHomeFiles = [".netrc", ".git-credentials"];

    /// <summary>
    /// The denied places: <paramref name="PasswdHome"/> the operator's home from the passwd entry (null: unknown —
    /// every handoff is refused, fail closed, as the plugin refuses), <paramref name="Home"/> $HOME's side (null or
    /// empty: not checked; it is the v2 home in production), the v2 home and the server's password file (null or
    /// empty: not checked).
    /// </summary>
    internal sealed record Places(string? PasswdHome, string? Home, string? V2Home, string? PasswordFile);

    /// <summary>
    /// Why <paramref name="handoff"/> cannot be the handoff path, or null when it can: the shape, the denied places,
    /// the file itself (each its own check below).
    /// </summary>
    public static string? PathProblem(string? handoff, Places places)
    {
        if (ShapeProblem(handoff) is { } shape)
        {
            return shape;
        }

        if (places.PasswdHome is not { Length: > 0 } passwd || !Path.IsPathFullyQualified(passwd))
        {
            return "the operator's home (its passwd entry) is not known, so the handoff cannot be checked against ~/.ssh and the other refused places (refused: #298)";
        }

        if (PlacesProblem(handoff!, places, passwd) is { } place)
        {
            return place;
        }

        return FileProblem(handoff!);
    }

    /// <summary>
    /// The path's shape: present, non-empty, at most <see cref="MaxPath"/> characters, without control characters,
    /// absolute, without a ".." part. Null when the shape holds.
    /// </summary>
    private static string? ShapeProblem(string? handoff)
    {
        if (handoff is null)
        {
            return "the session's metadata has no \"handoff\" key";
        }

        if (handoff.Length is 0)
        {
            return "the session's metadata \"handoff\" is not a non-empty string";
        }

        if (handoff.Length > MaxPath)
        {
            return string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"the session's metadata \"handoff\" is longer than {MaxPath} characters");
        }

        if (handoff.Any(c => c is (>= '\0' and <= '\x1f') or (>= '\x7f' and <= '\x9f')))
        {
            return "the session's metadata \"handoff\" holds a control character";
        }

        if (!Path.IsPathFullyQualified(handoff))
        {
            return "the session's metadata \"handoff\" is not an absolute path";
        }

        return handoff.Split('/').Contains("..", StringComparer.Ordinal)
            ? "the session's metadata \"handoff\" holds a \"..\" part"
            : null;
    }

    /// <summary>
    /// The denied places (each compared as it is spelled and as its real path, so a link into one is refused): the
    /// refused roots, the v2 home, the server's password file, and the refused folders and files under the operator's
    /// homes. Null when no place refuses the path.
    /// </summary>
    private static string? PlacesProblem(string handoff, Places places, string passwd)
    {
        try
        {
            List<string> paths = [Path.GetFullPath(handoff), ResolvedPath.Of(handoff)];
            if (UnderAny(paths, RefusedRoots, exact: false) is { } root)
            {
                return $"the session's metadata \"handoff\" is inside {root} (refused: #298)";
            }

            if (places.V2Home is { Length: > 0 } && UnderAny(paths, [places.V2Home], exact: false) is not null)
            {
                return "the session's metadata \"handoff\" is inside the opencode 2 home (refused: #298)";
            }

            if (places.PasswordFile is { Length: > 0 } && UnderAny(paths, [places.PasswordFile], exact: true) is not null)
            {
                return "the session's metadata \"handoff\" is the server's password file (refused: #298)";
            }

            return HomeProblem(paths, passwd, places.Home);
        }
        catch (Exception ex) when (ex is LaunchException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return $"the session's metadata \"handoff\" cannot be resolved to a real path ({ContextLine.Escape(ex.Message)}; refused: #298)";
        }
    }

    /// <summary>
    /// The refused folders and files under the operator's homes: the passwd entry's home, and $HOME's when it is a
    /// different one (M1, as the launcher's V2Home.ThisUsersV1Folders checks both). Null when none of them refuses.
    /// </summary>
    private static string? HomeProblem(List<string> paths, string passwd, string? home)
    {
        foreach (string side in HomeSides(passwd, home))
        {
            if (UnderAny(paths, RefusedHomeFolders.Select(f => Path.Combine(side, f)), exact: false) is { } folder)
            {
                return $"the session's metadata \"handoff\" is inside ~/{folder} (refused: #298)";
            }

            if (UnderAny(paths, RefusedHomeFiles.Select(f => Path.Combine(side, f)), exact: true) is { } file)
            {
                return $"the session's metadata \"handoff\" is ~/{file} (refused: #298)";
            }
        }

        return null;
    }

    /// <summary>
    /// The homes the refused folders and files are checked under: the passwd entry's home, and $HOME's when it is a
    /// different absolute one.
    /// </summary>
    private static List<string> HomeSides(string passwd, string? home)
    {
        return home is { Length: > 0 } && !string.Equals(Path.GetFullPath(home), Path.GetFullPath(passwd), StringComparison.Ordinal)
            ? [passwd, home]
            : [passwd];
    }

    /// <summary>
    /// The first of <paramref name="dirs"/> one of <paramref name="paths"/> is at or inside (<paramref
    /// name="exact"/>: at, never inside), the dirs compared as they are spelled and as their real paths; null when
    /// none matches.
    /// </summary>
    private static string? UnderAny(List<string> paths, IEnumerable<string> dirs, bool exact)
    {
        foreach (string dir in dirs)
        {
            foreach (string spelling in ResolvedPath.Spellings(dir))
            {
                string full = Path.GetFullPath(spelling);
                foreach (string p in paths)
                {
                    bool at = exact
                        ? string.Equals(p, full, StringComparison.Ordinal)
                        : ResolvedPath.IsAtOrUnder(p, full);
                    if (at)
                    {
                        return dir;
                    }
                }
            }
        }

        return null;
    }

    /// <summary>
    /// The file itself, its last component not followed (the plugin opens O_NOFOLLOW): a symlink where the handoff
    /// belongs is refused, a regular file must have one link; anything else is left to the read-back. Null when the
    /// file holds.
    /// </summary>
    private static string? FileProblem(string handoff)
    {
        if (!OperatingSystem.IsLinux())
        {
            return null;
        }

        string full = Path.GetFullPath(handoff);
        if (NativeMethods.EntryOf(full) is not { } entry)
        {
            return null;
        }

        if (entry.Type is EntryType.Symlink)
        {
            return "the session's metadata \"handoff\" is a symbolic link (refused: #298)";
        }

        return entry.Type is EntryType.Regular && entry.Links is not 1u
            ? $"the session's metadata \"handoff\" is a file with {entry.Links.ToString(System.Globalization.CultureInfo.InvariantCulture)} links, not 1 (a hard link is refused: #298)"
            : null;
    }

    /// <summary>
    /// The file read back through the rules (<see cref="ISuccessionApi.ReadHandoff"/>): the text of at most
    /// <see cref="MaxBytes"/> bytes of a regular file with one link at an allowed place; absent, not a regular file,
    /// unreadable, or white-space only gives no text and no problem (a handoff may be yet unwritten, and nothing is
    /// invented from what cannot be read); anything #298 refuses names itself in the problem.
    /// </summary>
    public static SuccessionHandoffRead Read(string path, Places places)
    {
        if (PathProblem(path, places) is { } refused)
        {
            return new SuccessionHandoffRead(path, refused, Text: null);
        }

        string full = Path.GetFullPath(path);
        if (RealPathProblem(full, places) is { } real)
        {
            return new SuccessionHandoffRead(path, real, Text: null);
        }

        return ReadBack(path, full);
    }

    /// <summary>
    /// The real path against the denied places again (a link placed since the check; the plugin re-checks the opened
    /// file's real path from /proc/self/fd). Null when it holds or cannot be resolved to anything refused.
    /// </summary>
    private static string? RealPathProblem(string full, Places places)
    {
        try
        {
            string real = ResolvedPath.Of(full);
            return string.Equals(real, full, StringComparison.Ordinal) ? null : PathProblem(real, places);
        }
        catch (Exception ex) when (ex is LaunchException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return $"the opened handoff file's real path cannot be resolved ({ContextLine.Escape(ex.Message)}; refused: #298)";
        }
    }

    /// <summary>
    /// The opened file's text: at most <see cref="MaxBytes"/> bytes of a regular file with one link; absent, not a
    /// regular file, unreadable, or white-space only gives no text and no problem (the plugin's read).
    /// </summary>
    private static SuccessionHandoffRead ReadBack(string path, string full)
    {
        try
        {
            if (!OperatingSystem.IsLinux() || NativeMethods.EntryOf(full) is not { } entry)
            {
                return new SuccessionHandoffRead(path, Problem: null, Text: null);
            }

            if (entry.Type is not EntryType.Regular)
            {
                return new SuccessionHandoffRead(path, Problem: null, Text: null);
            }

            if (entry.Links is not 1u)
            {
                return new SuccessionHandoffRead(path, $"the opened handoff file has {entry.Links} links, not 1 (a hard link is refused: #298)", Text: null);
            }

            return TextOf(path, full);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new SuccessionHandoffRead(path, Problem: null, Text: null);
        }
    }

    /// <summary>
    /// The opened regular file's bytes as UTF-8 text, at most <see cref="MaxBytes"/> of them; empty or white-space
    /// only is no text (nothing to declare), an over-cap file is refused.
    /// </summary>
    private static SuccessionHandoffRead TextOf(string path, string full)
    {
        using FileStream stream = File.Open(full, new FileStreamOptions { Mode = FileMode.Open, Access = FileAccess.Read, Share = FileShare.Read });
        byte[] buffer = new byte[MaxBytes + 1];
        int used = StreamRead.ReadFully(stream, buffer);
        if (used > MaxBytes)
        {
            return new SuccessionHandoffRead(path, $"the handoff file is larger than {MaxBytes} bytes (64 KiB; refused: #298)", Text: null);
        }

        string text;
        try
        {
            text = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(buffer, 0, used);
        }
        catch (System.Text.DecoderFallbackException)
        {
            return new SuccessionHandoffRead(path, "the handoff file is not valid UTF-8 text (refused: #298)", Text: null);
        }

        return text.Trim().Length is 0
            ? new SuccessionHandoffRead(path, Problem: null, Text: null)
            : new SuccessionHandoffRead(path, Problem: null, text);
    }
}
