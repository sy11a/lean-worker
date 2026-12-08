// The handoff claim of a repository (`status --lanes`, issue #344): the newest docs/handoff/*.md of
// the checkout, read minimally — the first title line and, per next-step/queue heading, the first
// two lines under it. No markdown parse beyond that; a file that cannot be read is still the
// claim, without words.

namespace LeanWorker;

internal static class LaneClaims
{
    private const int StepLimit = 160;

    private const int StepCount = 2;

    /// <summary>
    /// The newest handoff file of the checkout at <paramref name="root"/> (newest first; the first
    /// that reads wins), or null when the checkout has none.
    /// </summary>
    public static LaneClaim? Of(string root, ReadBudget budget)
    {
        if (!budget.Run(() => Files(Path.Combine(root, "docs", "handoff")), out List<(string Path, DateTimeOffset Mtime)>? files)
            || files is not { Count: > 0 })
        {
            return null;
        }

        foreach ((string path, DateTimeOffset mtime) in files)
        {
            if (StatusFile.Read(path, budget).Bytes is { } bytes)
            {
                return Parsed(path, mtime, bytes);
            }
        }

        (string newest, DateTimeOffset written) = files[0];
        return new LaneClaim(newest, written, Title: null, []);
    }

    /// <summary>
    /// The handoff files of <paramref name="folder"/> (no link), newest first; null when the folder
    /// cannot be listed.
    /// </summary>
    private static List<(string Path, DateTimeOffset Mtime)>? Files(string folder)
    {
        try
        {
            if (!Directory.Exists(folder) || StatusFile.IsLink(folder))
            {
                return [];
            }

            List<(string Path, DateTimeOffset Mtime)> files = [];
            foreach (string file in Directory.EnumerateFiles(folder, "*.md"))
            {
                Stamp(file, files);
            }

            files.Sort((x, y) => y.Mtime.CompareTo(x.Mtime));
            return files;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Adds <paramref name="file"/> with its write time, when it is a plain file; a file that
    /// cannot be examined is left out of the newest-first order.
    /// </summary>
    private static void Stamp(string file, List<(string Path, DateTimeOffset Mtime)> files)
    {
        try
        {
            FileInfo info = new(file);
            if (info.LinkTarget is null)
            {
                files.Add((file, new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero)));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// The claim's words: the first title line and, per next-step/queue heading, the first two
    /// lines under it.
    /// </summary>
    private static LaneClaim Parsed(string path, DateTimeOffset mtime, byte[] bytes)
    {
        string? title = null;
        List<string> steps = [];
        bool inStep = false;
        int taken = 0;
        foreach (string raw in Json.Utf8.GetString(bytes).Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            if (line.StartsWith('#'))
            {
                if (title is null && line.StartsWith("# ", StringComparison.Ordinal))
                {
                    title = Clip(line[2..].Trim());
                }

                inStep = steps.Count < StepCount && IsStep(line.TrimStart('#').Trim());
                taken = 0;
                continue;
            }

            if (inStep && taken < StepCount && line.Trim().Length > 0)
            {
                steps.Add(Clip(line.Trim()));
                taken++;
            }
        }

        return new LaneClaim(path, mtime, title, steps);
    }

    /// <summary>
    /// Whether a heading starts a next-step/queue section ("Next steps" included: the words are a
    /// prefix of it).
    /// </summary>
    private static bool IsStep(string heading)
    {
        return heading.Contains("next step", StringComparison.OrdinalIgnoreCase)
               || heading.Contains("queue", StringComparison.OrdinalIgnoreCase);
    }

    private static string Clip(string text) => text.Length > StepLimit ? text[..StepLimit] + TerminalText.CutMark : text;
}
