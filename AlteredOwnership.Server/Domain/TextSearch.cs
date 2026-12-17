using System.Globalization;
using System.Text;

namespace AlteredOwnership.Server.Domain;

/// <summary>
/// Case- and accent-insensitive text matching for search filters, consistent
/// with uniques-search-api, collection-api and the website.
/// </summary>
public static class TextSearch
{
    public static string Normalize(string? value)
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

    public static bool Matches(string? haystack, string? query)
    {
        var q = Normalize(query).Trim();
        if (q.Length == 0) return true;
        if (string.IsNullOrEmpty(haystack)) return false;

        var h = Normalize(haystack);
        foreach (var term in q.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (!h.Contains(term, StringComparison.Ordinal))
                return false;
        }

        return true;
    }
}
