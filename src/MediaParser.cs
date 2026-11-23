using System.Text.RegularExpressions;

namespace TorrServer.Emby;

public sealed record ParsedMediaFile(
    string Name,
    string Url,
    string Hash,
    string TorrentTitle);

public sealed record ParseIssue(
    string TorrentTitle,
    string FileName,
    string Reason);

public sealed class MediaParseResult
{
    public Dictionary<string, List<ParsedMediaFile>> Planned { get; } = new();
    public List<ParseIssue> Ambiguous { get; } = new();
    public List<ParseIssue> Errors { get; } = new();
    public Dictionary<string, SortedDictionary<int, int>> SeriesSummary { get; } = new();
    public int FilmCount { get; set; }
}

public static class MediaParser
{
    private static readonly Regex VideoRegex = new(
        @"\.(mkv|mp4|avi|mov|m4v|wmv|ts|webm|mpg|mpeg|m2ts|flv)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly (string Pattern, string Name)[] Shows =
    {
        (@"спецы|specy", "Спецы"),
        (@"полдень|polden", "Полдень"),
        (@"битва\s*экстрасенсов|bitva[ ._-]*ekstrasensov", "Битва экстрасенсов"),
        (@"экстрасенсы[ ._-]*битва[ ._-]*сильнейших", "Экстрасенсы. Битва сильнейших"),
        (@"солдат", "Солдаты"),
        (@"деревяшк", "Деревяшки"),
        (@"лесник|leshiy", "Лесник"),
        (@"дальнобойщик", "Дальнобойщики"),
        (@"форт[ ._-]*боярд|fort[ ._-]*boyard", "Форт Боярд"),
        (@"маша[ ._-]*и[ ._-]*медвед|masha[ ._-]*i[ ._-]*medved", "Маша и Медведь"),
        (@"винодел", "Виноделы"),
        (@"alien[ ._-]*earth", "Alien Earth")
    };

    public static bool IsVideo(string name) => VideoRegex.IsMatch(name);

    public static string Clean(string value)
    {
        var name = Uri.UnescapeDataString(value ?? "");
        name = Regex.Replace(
            name,
            @"\.(mkv|mp4|avi|mov|m4v|wmv|ts|webm|mpg|mpeg|m2ts|flv)$",
            "",
            RegexOptions.IgnoreCase);

        return Regex.Replace(name, @"\s+", " ").Trim(' ', '.', '_', '-');
    }

    public static string Safe(string value)
    {
        var name = Regex.Replace(value ?? "", @"[<>:""/\\|?*\x00-\x1f]", " ");
        name = Regex.Replace(name, @"\s+", " ").Trim(' ', '.');

        if (name.Length > 150)
            name = name[..150];

        return string.IsNullOrWhiteSpace(name) ? "Без названия" : name;
    }

    public static int SeasonFrom(string value)
    {
        string[] patterns =
        {
            @"\bS(\d{1,2})(?:[ ._-]*E\d{1,3})?",
            @"\b(\d{1,2})\s*сезон",
            @"\bсезон\s*(\d{1,2})",
            @"\bseason\s*(\d{1,2})"
        };

        foreach (var pattern in patterns)
        {
            var match = Regex.Match(value, pattern, RegexOptions.IgnoreCase);
            if (match.Success && int.TryParse(match.Groups[1].Value, out var season))
                return season;
        }

        return 1;
    }

    public static (int? Season, int Episode)? EpisodeFrom(string value)
    {
        string[] patterns =
        {
            @"\bS(\d{1,2})[ ._-]*E(\d{1,3})\b",
            @"\b(\d{1,2})x(\d{1,3})\b",
            @"\b(\d{1,2})[ ._-]*сер(?:ия|ии|\.?)\b",
            @"\bсер(?:ия|ии)\s*(\d{1,3})\b"
        };

        for (var i = 0; i < patterns.Length; i++)
        {
            var match = Regex.Match(value, patterns[i], RegexOptions.IgnoreCase);
            if (!match.Success)
                continue;

            if (i < 2)
            {
                return (
                    int.Parse(match.Groups[1].Value),
                    int.Parse(match.Groups[2].Value));
            }

            return (null, int.Parse(match.Groups[1].Value));
        }

        return null;
    }

    public static string? KnownShow(string value)
    {
        foreach (var (pattern, name) in Shows)
        {
            if (Regex.IsMatch(value, pattern, RegexOptions.IgnoreCase))
                return name;
        }

        return null;
    }

    public static string? ShowTitle(string torrentTitle, IEnumerable<string> filenames)
    {
        var name = KnownShow(torrentTitle);
        if (name != null)
            return name;

        foreach (var filename in filenames)
        {
            name = KnownShow(filename);
            if (name != null)
                return name;
        }

        return null;
    }

    public static string MovieTitle(string filename, string torrentTitle)
    {
        if (Regex.IsMatch(
            filename + " " + torrentTitle,
            @"заклятие[ ._-]*2|conjuring[ ._-]*2",
            RegexOptions.IgnoreCase))
        {
            return "Заклятие 2 (2016)";
        }

        var name = Clean(filename);
        name = Regex.Replace(
            name,
            @"[ ._-]+\(?(?:WEB-DL|WEBRip|BDRip|BluRay|HDRip|DVDRip|2160p|1080p|720p|480p)\)?.*$",
            "",
            RegexOptions.IgnoreCase);

        name = Regex.Replace(name, @"[._]+", " ");
        name = Regex.Replace(name, @"\s+", " ").Trim(' ', '_', '-');

        if (string.IsNullOrWhiteSpace(name) || Regex.IsMatch(name, @"^\d+$"))
            name = Clean(torrentTitle);

        return Safe(name);
    }
}
