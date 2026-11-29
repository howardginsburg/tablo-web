using System.Text;
using TabloWeb.Models;

namespace TabloWeb;

/// <summary>
/// The guide search: a look through the two weeks of listings already held in memory, so it costs
/// the Tablo nothing however often someone types. It matches what the page shows — the title, and
/// the episode, film year or game beneath it — word by word, ignoring case, accents and
/// punctuation, so "greys anatomy" finds Grey's Anatomy and "steelers" finds the game.
/// </summary>
public static class GuideSearch
{
    /// <summary>The most results the page is sent; any beyond it are only counted.</summary>
    public const int Limit = 200;

    /// <summary>What a search can be narrowed to, with or without any words.</summary>
    public static readonly string[] Kinds = ["movies", "sports", "new"];

    public static (int Total, List<AiringDto> Airings) Find(IEnumerable<GuideAiring> airings, string text, string? kind)
    {
        var words = Fold(text).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var found = airings
            .Where(a => kind switch
            {
                "movies" => a.MovieAiring is not null,
                "sports" => a.Event is not null || a.SportPath is not null,
                "new" => a.Qualifiers.Contains("new", StringComparer.OrdinalIgnoreCase),
                _ => true
            })
            .Select(AiringDto.From)
            .OfType<AiringDto>()
            .Where(a => words.All(Fold($"{a.Title} {a.Subtitle}").Contains))
            .OrderBy(a => a.StartUtc)
            .ToList();
        return (found.Count, found.Take(Limit).ToList());
    }

    /// <summary>
    /// Lower case, with the accents off the common Latin letters and the punctuation out, words
    /// one space apart. Apostrophes, full stops and hyphens close up rather than split, so
    /// "S.W.A.T." reads as "swat" and "9-1-1" as "911". The site runs with invariant globalization,
    /// which has no culture-aware matching to lean on.
    /// </summary>
    internal static string Fold(string? s)
    {
        var folded = new StringBuilder(s?.Length ?? 0);
        foreach (var c in (s ?? "").ToLowerInvariant())
        {
            var f = c switch
            {
                'à' or 'á' or 'â' or 'ã' or 'ä' or 'å' => 'a',
                'ç' => 'c',
                'è' or 'é' or 'ê' or 'ë' => 'e',
                'ì' or 'í' or 'î' or 'ï' => 'i',
                'ñ' => 'n',
                'ò' or 'ó' or 'ô' or 'õ' or 'ö' => 'o',
                'ù' or 'ú' or 'û' or 'ü' => 'u',
                'ý' or 'ÿ' => 'y',
                _ => c
            };
            if (char.IsLetterOrDigit(f)) folded.Append(f);
            else if (f is '\'' or '’' or '.' or '-') continue;
            else if (folded.Length > 0 && folded[^1] != ' ') folded.Append(' ');
        }
        return folded.ToString().TrimEnd();
    }
}
