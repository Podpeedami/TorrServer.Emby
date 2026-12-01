using System.Text.Json;
using System.Text.RegularExpressions;

namespace TorrServer.Emby;

public sealed class MediaPlanner
{
    public async Task<MediaParseResult> BuildAsync(
        TorrServerClient client,
        PluginConfiguration config,
        CancellationToken cancellationToken = default)
    {
        var result = new MediaParseResult();
        var torrents = await client.GetTorrentsAsync(cancellationToken);

        Console.WriteLine($"Раздач: {torrents.Count}");

        // Защита от пустого ответа TorrServer.
        if (torrents.Count == 0)
        {
            result.Errors.Add(new ParseIssue(
                "TorrServer",
                "",
                "Получен пустой список. Синхронизация запрещена."));
            return result;
        }

        for (var index = 0; index < torrents.Count; index++)
        {
            var torrent = torrents[index];

            var title = TorrServerClient.GetString(
                torrent, "title", "name", "Name");

            if (string.IsNullOrWhiteSpace(title))
                title = "Без названия";

            var hash = TorrServerClient.GetString(
                torrent, "hash", "Hash");

            if (string.IsNullOrWhiteSpace(hash))
            {
                result.Errors.Add(new ParseIssue(
                    title, "", "Нет hash в записи TorrServer"));
                continue;
            }

            List<(string Name, string Url)> files;

            try
            {
                var playlist = await client.GetPlaylistAsync(
                    hash, cancellationToken);

                files = playlist
                    .Where(file => MediaParser.IsVideo(file.Name))
                    .Select(file => (
                        MediaParser.Clean(file.Name),
                        file.Url))
                    .ToList();
            }
            catch (Exception ex)
            {
                result.Errors.Add(new ParseIssue(
                    title, "", ex.Message));
                continue;
            }

            if (files.Count == 0)
                continue;

            var names = files.Select(file => file.Name).ToList();
            var combined = title + " " + string.Join(" ", names);
            var show = MediaParser.ShowTitle(title, names);

            var isStarTrek = Regex.IsMatch(
                title,
                @"\bstar[ ._-]*trek\b",
                RegexOptions.IgnoreCase);

            // Star Trek — коллекция полнометражных фильмов.
            if (isStarTrek && files.Count > 1)
                show = null;

            var titleEpisode = MediaParser.EpisodeFrom(title);

            var explicitEpisodeNames = names
                .Select(MediaParser.EpisodeFrom)
                .ToList();

            var hasSxe =
                Regex.IsMatch(combined,
                    @"\bS\d{1,2}[ ._-]*E\d{1,3}\b",
                    RegexOptions.IgnoreCase)
                ||
                Regex.IsMatch(combined,
                    @"\b\d{1,2}x\d{1,3}\b",
                    RegexOptions.IgnoreCase);

            var explicitSeries =
                show != null ||
                Regex.IsMatch(title,
                    @"\bс[еe]зон\b|\bseason\b|\d+\s*с[еe]р(?:ии|ий)\s+из\s+\d+",
                    RegexOptions.IgnoreCase);

            if (show == null && (hasSxe || titleEpisode.HasValue || explicitSeries))
            {
                var cleanedTitle = MediaParser.CleanShowTitle(title);
                if (!string.IsNullOrWhiteSpace(cleanedTitle))
                    show = MediaParser.Safe(cleanedTitle);
            }

            var isSeries = show != null &&
                (explicitSeries ||
                 hasSxe ||
                 titleEpisode.HasValue ||
                 explicitEpisodeNames.Any(x => x.HasValue));

            // Форт Боярд всегда считаем сериалом.
            if (Regex.IsMatch(
                title,
                @"форт[ ._-]*боярд|fort[ ._-]*boyard",
                RegexOptions.IgnoreCase))
            {
                show = "Форт Боярд";
                isSeries = true;
            }

            if (show != null && !isSeries && explicitSeries)
                isSeries = true;

            if (isSeries)
            {
                var seasonDefault = MediaParser.SeasonFrom(title);

                foreach (var file in files)
                {
                    var episode = MediaParser.EpisodeFrom(file.Name);

                    if (!episode.HasValue)
                        episode = MediaParser.EpisodeFrom(title);

                    int season;
                    int number;

                      if (episode.HasValue)
                      {
                          season = episode.Value.Season ?? seasonDefault;
                          number = episode.Value.Episode;
                      }
                      else if (Regex.IsMatch(
                          file.Name,
                            @"\b(\d{1,2})[-_ ](\d{1,3})\b",
                          RegexOptions.IgnoreCase))
                      {
                          var match = Regex.Match(
                              file.Name,
                              @"\b(\d{1,2})[-_ ](\d{1,3})\b",
                              RegexOptions.IgnoreCase);

                          season = int.Parse(match.Groups[1].Value);
                          number = int.Parse(match.Groups[2].Value);
                      }
                      else if (show == "Солдаты")
                      {
                          var match = Regex.Match(
                              file.Name,
                              @"^\s*(\d{1,3})[ ._-]");

                          if (match.Success)
                          {
                              number = int.Parse(match.Groups[1].Value);
                              season = number <= 52 ? 1 : 2;
                          }
                          else
                          {
                              result.Ambiguous.Add(new ParseIssue(
                                  title, file.Name,
                                  "Возможно бонусный материал"));
                              continue;
                          }
                      }
                      else if (explicitSeries)
                      {
                          var match = Regex.Match(
                              file.Name,
                              @"^\s*(\d{1,3})[ ._-]");

                          if (match.Success)
                          {
                              season = seasonDefault;
                              number = int.Parse(match.Groups[1].Value);
                          }
                          else
                          {
                              result.Ambiguous.Add(new ParseIssue(
                                  title, file.Name,
                                  "Не распознана серия"));
                              continue;
                          }
                      }
                      else
                      {
                          result.Ambiguous.Add(new ParseIssue(
                              title, file.Name,
                              "Неоднозначный сериал"));
                          continue;
                      }
                    var episodeCode = $"S{season:00}E{number:00}";
                    var safeShow = MediaParser.Safe(show!);
                    var safeEpisodeTitle = MediaParser.Safe(show!);

                    const int maxNameLength = 150;
                    var suffix = $" - {episodeCode}";
                    if (safeEpisodeTitle.Length > maxNameLength - suffix.Length)
                        safeEpisodeTitle = safeEpisodeTitle[..(maxNameLength - suffix.Length)];

                    var episodeName = safeEpisodeTitle.TrimEnd(' ', '.', '-') + suffix;

                    var path = Path.Combine(
                        config.SeriesPath,
                        safeShow,
                        $"Season {season:00}",
                        episodeName + ".strm");

                    AddPlanned(result, path, new ParsedMediaFile(
                        file.Name, file.Url, hash, title));

                    if (!result.SeriesSummary.TryGetValue(show!, out var seasons))
                    {
                        seasons = new SortedDictionary<int, int>();
                        result.SeriesSummary[show!] = seasons;
                    }

                    seasons.TryGetValue(season, out var count);
                    seasons[season] = count + 1;
                }
            }
            else
            {
                // Несколько видеофайлов без признаков сериала
                // не превращаем автоматически в эпизоды.
                if (files.Count > 1 && !isStarTrek)
                {
                    result.Ambiguous.Add(new ParseIssue(
                        title,
                        string.Join(", ", names.Take(5)),
                        $"Несколько видеофайлов: {files.Count}"));
                    continue;
                }

                foreach (var file in files)
                {
                    var name = MediaParser.MovieTitle(
                        file.Name, title);

                    var path = Path.Combine(
                        config.FilmsPath,
                        name,
                        name + ".strm");

                    AddPlanned(result, path, new ParsedMediaFile(
                        file.Name, file.Url, hash, title));

                    result.FilmCount++;
                }
            }

            if ((index + 1) % 20 == 0)
                Console.WriteLine(
                    $"Проверено {index + 1}/{torrents.Count}");
        }

        return result;
    }

    private static void AddPlanned(
        MediaParseResult result,
        string path,
        ParsedMediaFile file)
    {
        if (!result.Planned.TryGetValue(path, out var entries))
        {
            entries = new List<ParsedMediaFile>();
            result.Planned[path] = entries;
        }

        entries.Add(file);
    }

    public static List<string> FindConflicts(MediaParseResult result)
    {
        var conflicts = new List<string>();

        foreach (var (path, entries) in result.Planned)
        {
            var unique = entries
                .Select(x => (x.Hash, x.Url))
                .Distinct()
                .Count();

            if (unique > 1)
                conflicts.Add(path);
        }

        return conflicts;
    }
}
