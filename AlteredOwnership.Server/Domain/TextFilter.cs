using System.Globalization;

namespace AlteredOwnership.Server.Domain;

/// <summary>
/// Parsed case- and accent-insensitive multi-term text filter backed by ICU
/// (<see cref="CompareOptions.IgnoreCase"/> | <see cref="CompareOptions.IgnoreNonSpace"/>),
/// aligned with <c>DeckApi</c>, <c>CardApi</c>, <c>SearchApi</c>, and <c>alteredcore-website</c>.
/// </summary>
public readonly struct TextFilter
{
    /// <summary>Upper bound on distinct terms kept from a query to guard matching loops.</summary>
    public const int MaxTerms = 10;

    private const CompareOptions MatchOptions = CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace;
    private static readonly CompareInfo Compare = CultureInfo.InvariantCulture.CompareInfo;
    private static readonly StringComparer TermComparer = Compare.GetStringComparer(MatchOptions);

    private readonly string[]? _terms;

    private TextFilter(string[] terms) => _terms = terms;

    public static TextFilter Empty => default;

    public bool IsEmpty => _terms is null or { Length: 0 };

    public IReadOnlyList<string> Terms => _terms ?? [];

    public static TextFilter Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return Empty;

        var terms = raw
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Where(t => !TermComparer.Equals(t, string.Empty))
            .Distinct(TermComparer)
            .Take(MaxTerms)
            .ToArray();

        return terms.Length == 0 ? Empty : new TextFilter(terms);
    }

    public bool Matches(string? text)
    {
        if (IsEmpty) return true;
        if (string.IsNullOrEmpty(text)) return false;

        foreach (var term in _terms!)
        {
            if (Compare.IndexOf(text, term, MatchOptions) < 0)
                return false;
        }

        return true;
    }
}
