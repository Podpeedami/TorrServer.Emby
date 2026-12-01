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
        (@"blade[ ._-]*runner[ ._-]*2099|бегущий[ ._-]*по[ ._-]*лезвию[ ._-]*2099", "Бегущий по лезвию 2099"),
        (@"rings[ ._-]*of[ ._-]*power|властелин[ ._-]*колец.*кольца[ ._-]*власти", "Властелин колец — Кольца власти"),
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

    public static string CleanShowTitle(string value)
    {
        var name = value ?? "";

        // Оставляем только основное название до уточнений в скобках.
        var qualifier = name.IndexOf('(');
        if (qualifier >= 0)
            name = name[..qualifier];

        // Удаляем год и следующие за ним сведения о релизе.
        name = Regex.Replace(name,
            @"\s*(?:[/|]\s*)?(?:19|20)\d{2}\b.*$", "",
            RegexOptions.IgnoreCase);

        // Удаляем обозначения сезона и серии.
        name = Regex.Replace(name,
            @"[ ._:/-]*(?:S\d{1,2}(?:[ ._-]*E\d{1,3})?|\d{1,2}x\d{1,3}|с[еe]зон\s*\d{1,2}|season\s*\d{1,2}|с[еe]р(?:ия|ии|ий)\b).*$",
            "", RegexOptions.IgnoreCase);

        // Удаляем хвостовые квадратные скобки и обозначения релиз-групп.
        name = Regex.Replace(name, @"\s*\[[^\]]*\]\s*$", "");
        name = Regex.Replace(name,
            @"\s*[-–—]\s*(?:LostFilm(?:\.TV)?|HDrezka)\s*$",
            "", RegexOptions.IgnoreCase);

        name = Regex.Replace(name, @"[._]+", " ");
        name = Regex.Replace(name, @"\s+", " ").Trim(' ', '.', '_', '-');

        return name;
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
        if (Regex.IsMatch(filename + " " + torrentTitle,
            @"заклятие[ ._-]*2|conjuring[ ._-]*2",
            RegexOptions.IgnoreCase))
            return "Заклятие 2 (2016)";

        var name = Clean(filename);

        // Удаляем квадратные скобки с техническими данными и метаданными.
        name = Regex.Replace(name, @"\s*\[[^\]]*\]", "");

        // Запоминаем, был ли год выпуска в скобках.
        var hasParenthesizedYear = Regex.IsMatch(name, @"\((?:19|20)\d{2}\)");
        name = Regex.Replace(name, @"\s*\((?:19|20)\d{2}\)", "");

        // Год перед техническими тегами удаляем, только если года в скобках не было.
        if (!hasParenthesizedYear)
            name = Regex.Replace(name, @"[ ._-]+(?:19|20)\d{2}(?=[ ._-]+(?:WEB[- .]?DL|WEBRip|BDRip|BluRay|HDRip|DVDRip|2160p|1080p|720p|480p|H\.?264|x264|x265|HEVC|AVC|AAC|DTS|HDR10?|10bit|8bit)\b).*?$", "", RegexOptions.IgnoreCase);
        // Удаляем технические характеристики и всё после них.
        name = Regex.Replace(name,
            @"(?:^|[\s._-])(?:WEB[- .]?DL|WEBRip|BDRip|BluRay|HDRip|DVDRip|2160p|1080p|720p|480p|H\.?264|x264|x265|HEVC|AVC|AAC|DTS|HDR10?|10bit|8bit)\b.*$",
            "", RegexOptions.IgnoreCase);

        // Удаляем хвостовые пояснения в круглых скобках.
        for (var i = 0; i < 8; i++)
        {
            var cleaned = Regex.Replace(name, @"\s*\([^)]*\)\s*$", "");
            if (cleaned == name)
                break;
            name = cleaned;
        }

        // Удаляем релиз-группы.
        name = Regex.Replace(name,
            @"\s*[-–—]\s*(?:LostFilm(?:\.TV)?|HDrezka)\s*$",
            "", RegexOptions.IgnoreCase);

        name = Regex.Replace(name, @"[._]+", " ");
        name = Regex.Replace(name, @"\s+", " ").Trim(' ', '.', '_', '-');

        if (string.IsNullOrWhiteSpace(name) || Regex.IsMatch(name, @"^\d+$"))
            name = Clean(torrentTitle);

        return Safe(name);
    }
}
