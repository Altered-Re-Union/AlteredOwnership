using System.Globalization;
using System.Text;

namespace AlteredOwnership.Server.Domain;

/// <summary>
/// Parsed case- and accent-insensitive multi-term text filter, aligned with
/// <c>DeckApi</c>, <c>CardApi</c>, <c>SearchApi</c>, and <c>alteredcore-website</c>.
/// Parses, deduplicates, and caps query terms once so callers never re-normalize per item
/// and cannot swap haystack and query arguments.
/// </summary>
public readonly struct TextFilter
{
    /// <summary>Upper bound on distinct terms kept from a query to guard matching loops.</summary>
    public const int MaxTerms = 10;

    private readonly string[]? _terms;

    private TextFilter(string[] terms) => _terms = terms;

    public static TextFilter Empty => default;

    public bool IsEmpty => _terms is null or { Length: 0 };

    public IReadOnlyList<string> Terms => _terms ?? [];

    public static TextFilter Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return Empty;

        var folded = Fold(raw).Trim();
        if (folded.Length == 0) return Empty;

        var terms = folded
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.Ordinal)
            .Take(MaxTerms)
            .ToArray();

        return terms.Length == 0 ? Empty : new TextFilter(terms);
    }

    public bool Matches(string? text)
    {
        if (IsEmpty) return true;
        if (string.IsNullOrEmpty(text)) return false;
        return MatchesFolded(Fold(text));
    }

    /// <summary>Matches against text already normalized with <see cref="Fold"/>.</summary>
    public bool MatchesFolded(ReadOnlySpan<char> foldedText)
    {
        if (IsEmpty) return true;
        if (foldedText.IsEmpty) return false;

        foreach (var term in _terms!)
        {
            if (!foldedText.Contains(term, StringComparison.Ordinal))
                return false;
        }

        return true;
    }

    public static string Fold(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;

        var decomposed = value.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (var ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
                continue;

            switch (ch)
            {
                case '\u2018':
                case '\u2019':
                    sb.Append('\'');
                    break;
                case 'Œ':
                case 'œ':
                    sb.Append("oe");
                    break;
                case 'Æ':
                case 'æ':
                    sb.Append("ae");
                    break;
                case 'ß':
                case 'ẞ':
                    sb.Append("ss");
                    break;
                case 'Ø':
                case 'ø':
                    sb.Append('o');
                    break;
                case 'Ł':
                case 'ł':
                case 'Ŀ':
                case 'ŀ':
                    sb.Append('l');
                    break;
                case 'Ħ':
                case 'ħ':
                    sb.Append('h');
                    break;
                case 'ı':
                    sb.Append('i');
                    break;
                case 'Ŧ':
                case 'ŧ':
                    sb.Append('t');
                    break;
                case 'Đ':
                case 'đ':
                case 'Ð':
                case 'ð':
                    sb.Append('d');
                    break;
                case 'Þ':
                case 'þ':
                    sb.Append("th");
                    break;
                default:
                    sb.Append(char.ToLowerInvariant(ch));
                    break;
            }
        }

        return sb.ToString();
    }
}
