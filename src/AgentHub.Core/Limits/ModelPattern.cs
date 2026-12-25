using System.Text.RegularExpressions;

namespace AgentHub.Core.Limits;

/// <summary>Globs (* and ?) on model ids, case-insensitive.</summary>
public static partial class ModelPattern
{
    /// <summary>
    /// A dated snapshot also matches as its undated name: otherwise asking for "claude-opus-5-20260101"
    /// would walk past a rule or price written for "claude-opus-5".
    /// </summary>
    public static bool Matches(string pattern, string model)
    {
        if (Glob(pattern, model)) return true;
        var undated = Undated(model);
        return undated.Length != model.Length && Glob(pattern, undated);
    }

    public static bool MatchesAny(IEnumerable<string> patterns, string model)
    {
        foreach (var p in patterns)
            if (Matches(p, model)) return true;
        return false;
    }

    public static bool IsExact(string pattern) => pattern.AsSpan().IndexOfAny('*', '?') < 0;

    public static bool SameModel(string a, string b) =>
        Undated(a).Equals(Undated(b), StringComparison.OrdinalIgnoreCase);

    public static string Undated(string model)
    {
        var m = DateSuffix().Match(model);
        return m.Success && m.Index > 0 ? model[..m.Index] : model;
    }

    [GeneratedRegex(@"-20\d{2}-?\d{2}-?\d{2}$", RegexOptions.CultureInvariant)]
    private static partial Regex DateSuffix();

    private static bool Glob(ReadOnlySpan<char> pattern, ReadOnlySpan<char> text)
    {
        int p = 0, t = 0, star = -1, mark = 0;
        while (t < text.Length)
        {
            if (p < pattern.Length && pattern[p] == '*') { star = p++; mark = t; }
            else if (p < pattern.Length && (pattern[p] == '?' || char.ToLowerInvariant(pattern[p]) == char.ToLowerInvariant(text[t]))) { p++; t++; }
            else if (star >= 0) { p = star + 1; t = ++mark; }
            else return false;
        }
        while (p < pattern.Length && pattern[p] == '*') p++;
        return p == pattern.Length;
    }
}
