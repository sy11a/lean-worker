namespace LeanWorker;

/// <summary>
/// The handoff's mintable-work declaration (design §3.2): a first-level <c>Succession:</c> line — outside a fenced
/// code block — whose value is <c>continue</c> (an em dash and the next round may follow) or <c>none</c>. Missing or
/// any other value is malformed: nothing spawns, needs-attention (Q3: a spawn default could loop).
/// </summary>
internal sealed record SuccessionDeclaration(SuccessionDeclarationKind Kind, string? Value)
{
    public const string Keyword = "Succession:";

    public static SuccessionDeclaration Parse(string text)
    {
        bool fenced = false;
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length is 0)
            {
                continue;
            }

            if (line.StartsWith("```", StringComparison.Ordinal) || line.StartsWith("~~~", StringComparison.Ordinal))
            {
                fenced = !fenced;
                continue;
            }

            if (fenced || !line.StartsWith(Keyword, StringComparison.Ordinal))
            {
                continue;
            }

            string value = line[Keyword.Length..].Trim();
            if (IsContinue(value))
            {
                return new SuccessionDeclaration(SuccessionDeclarationKind.Continue, value);
            }

            return string.Equals(value, "none", StringComparison.Ordinal)
                ? new SuccessionDeclaration(SuccessionDeclarationKind.None, value)
                : new SuccessionDeclaration(SuccessionDeclarationKind.Malformed, value);
        }

        return new SuccessionDeclaration(SuccessionDeclarationKind.Missing, Value: null);
    }

    /// <summary>
    /// The next-round line a <see cref="SuccessionDeclarationKind.Continue"/> value carries after its dash (the
    /// steer's digest, WP-L4's shape), null when the value is a bare <c>continue</c> or the declaration is none.
    /// Never the file's content beyond that one line.
    /// </summary>
    public string? NextRound
    {
        get
        {
            if (Kind is not SuccessionDeclarationKind.Continue || Value is null || Value.Length <= KeywordContinue.Length)
            {
                return null;
            }

            string rest = Value[KeywordContinue.Length..].Trim().TrimStart('—', '–', '-', ' ').Trim();
            return rest.Length > 0 ? rest : null;
        }
    }

    private const string KeywordContinue = "continue";

    /// <summary>
    /// Whether the value declares a next round: <c>continue</c>, optionally followed by the dash and one line of next
    /// round the steer asks for (the em dash of the design's form, or its ASCII stand-ins).
    /// </summary>
    private static bool IsContinue(string value)
    {
        return value is "continue"
            || value.StartsWith("continue ", StringComparison.Ordinal)
            || value.StartsWith("continue —", StringComparison.Ordinal)
            || value.StartsWith("continue -", StringComparison.Ordinal);
    }
}
