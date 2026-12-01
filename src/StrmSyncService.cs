namespace TorrServer.Emby;

public sealed record StrmSyncResult(
    int Created,
    int Updated,
    int Skipped,
    IReadOnlyList<string> ChangedPaths);

public static class StrmSyncService
{
    private sealed record PlannedWrite(
        string Root,
        string RelativePath,
        string Url,
        StrmManifest Manifest,
        string ManifestPath);

    private sealed record PlannedDelete(
        string Root,
        StrmManifestEntry Entry,
        StrmManifest Manifest);

    public static StrmSyncResult Synchronize(
        MediaParseResult result,
        string filmsRoot,
        string seriesRoot,
        string filmsManifestPath,
        string seriesManifestPath)
    {
        ArgumentNullException.ThrowIfNull(result);

        if (result.Errors.Count > 0)
            throw new InvalidDataException(
                $"Ошибки разбора TorrServer: {result.Errors.Count}. Запись отменена.");

        if (result.Ambiguous.Count > 0)
            throw new InvalidDataException(
                $"Неоднозначные файлы: {result.Ambiguous.Count}. Запись отменена.");

        var conflicts = MediaPlanner.FindConflicts(result);
        if (conflicts.Count > 0)
        {
            var details = conflicts.Select(path =>
                $"{path} <= " + string.Join(" | ", result.Planned[path].Select(x =>
                    $"torrent='{x.TorrentTitle}', file='{x.Name}', hash='{x.Hash}'")));
            throw new InvalidDataException(
                $"Конфликты путей: {conflicts.Count}: {string.Join("; ", details)}. Запись отменена.");
        }

        if (result.Planned.Count == 0)
            throw new InvalidDataException(
                "Пустой план. Запись отменена.");

        var films = Path.GetFullPath(filmsRoot);
        var series = Path.GetFullPath(seriesRoot);
        var filmsManifest = Path.GetFullPath(filmsManifestPath);
        var seriesManifest = Path.GetFullPath(seriesManifestPath);

        if (!Directory.Exists(films) || !Directory.Exists(series))
            throw new DirectoryNotFoundException(
                "Оба корня медиатеки должны существовать.");

        if (SamePath(films, series) ||
            IsInside(films, series) ||
            IsInside(series, films))
            throw new InvalidDataException(
                "Корни фильмов и сериалов пересекаются.");

        if (SamePath(filmsManifest, seriesManifest))
            throw new InvalidDataException(
                "Пути манифестов совпадают.");

        if (IsInside(films, filmsManifest) ||
            IsInside(series, filmsManifest) ||
            IsInside(films, seriesManifest) ||
            IsInside(series, seriesManifest))
            throw new InvalidDataException(
                "Манифесты должны находиться вне медиатек.");

        // Загружаем оба манифеста до начала любых изменений.
        var filmsData = StrmManifestStore.Load(filmsManifest);
        var seriesData = StrmManifestStore.Load(seriesManifest);

        var writes = new List<PlannedWrite>();
        var desiredFilms = new HashSet<string>(StringComparer.Ordinal);
        var desiredSeries = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (path, entries) in result.Planned)
        {
            if (entries is null || entries.Count == 0)
                throw new InvalidDataException(
                    "Пустая запись в плане: " + path);

            var fullPath = Path.GetFullPath(path);

            var inFilms = IsInside(films, fullPath);
            var inSeries = IsInside(series, fullPath);

            if (inFilms == inSeries)
                throw new InvalidDataException(
                    "Путь не принадлежит ровно одному корню медиатеки: " + path);

            var root = inFilms ? films : series;
            var relative = Path.GetRelativePath(root, fullPath)
                .Replace(Path.DirectorySeparatorChar, '/');

            if (relative == "." ||
                relative.StartsWith("../", StringComparison.Ordinal) ||
                Path.IsPathRooted(relative) ||
                !relative.EndsWith(".strm", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(
                    "Недопустимый путь в плане: " + path);

            var uniqueUrls = entries
                .Select(x => x.Url)
                .Distinct(StringComparer.Ordinal)
                .ToList();

            if (uniqueUrls.Count != 1)
                throw new InvalidDataException(
                    "Несколько URL для одного файла: " + path);

            var url = uniqueUrls[0];

            if (string.IsNullOrWhiteSpace(url) ||
                url.Contains('\r') || url.Contains('\n') ||
                !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp &&
                 uri.Scheme != Uri.UriSchemeHttps))
                throw new InvalidDataException(
                    "Недопустимый URL: " + path);

            var desired = inFilms ? desiredFilms : desiredSeries;
            if (!desired.Add(relative))
                throw new InvalidDataException("Повтор пути в плане: " + relative);

            var manifest = inFilms ? filmsData : seriesData;
            var manifestPath = inFilms ? filmsManifest : seriesManifest;

            var existingEntry = manifest.Files.SingleOrDefault(
                x => string.Equals(
                    x.RelativePath, relative, StringComparison.Ordinal));

            // Не переписываем неизменённый файл, которым владеет плагин.
            if (existingEntry is not null &&
                string.Equals(existingEntry.Url, url, StringComparison.Ordinal) &&
                StrmManifestStore.IsOwnedAndUnmodified(
                    root, fullPath, existingEntry))
            {
                continue;
            }

            writes.Add(new PlannedWrite(
                root, relative, url, manifest, manifestPath));
        }

        // Проверяем, что один относительный путь не повторяется
        // в пределах одного корня.
        var duplicateWrite = writes
            .GroupBy(
                x => x.Root + "\0" + x.RelativePath,
                StringComparer.Ordinal)
            .FirstOrDefault(x => x.Count() > 1);

        if (duplicateWrite is not null)
            throw new InvalidDataException(
                "Повтор пути в плане: " + duplicateWrite.Key);

        // Формируем список устаревших записей манифестов.
        var deletes = new List<PlannedDelete>();

        deletes.AddRange(filmsData.Files
            .Where(x => !desiredFilms.Contains(x.RelativePath))
            .Select(x => new PlannedDelete(films, x, filmsData)));

        deletes.AddRange(seriesData.Files
            .Where(x => !desiredSeries.Contains(x.RelativePath))
            .Select(x => new PlannedDelete(series, x, seriesData)));

        // Сначала проверяем все записи и все удаления.
        // Ни один файл пока не изменяется.
        foreach (var write in writes)
        {
            StrmUpdater.ValidateTarget(
                write.Root,
                write.RelativePath,
                write.Manifest);
        }

        foreach (var delete in deletes)
            StrmUpdater.ValidateDeleteTarget(delete.Root, delete.Entry);

        // Все проверки завершены. Начинаем запись.
        var created = 0;
        var updated = 0;
        var changedPaths = new List<string>(writes.Count);

        foreach (var write in writes)
        {
            var resultItem = StrmUpdater.WriteOrUpdate(
                write.Root,
                write.RelativePath,
                write.Url,
                write.Manifest);

            // Сохраняем манифест сразу после каждой успешной записи.
            StrmManifestStore.Save(
                write.ManifestPath,
                write.Manifest);

            changedPaths.Add(Path.GetFullPath(
                Path.Combine(write.Root, write.RelativePath)));

            if (resultItem.Action == StrmUpdateAction.Created)
                created++;
            else
                updated++;
        }

        // Удаляем только проверенные файлы, принадлежащие плагину.
        foreach (var delete in deletes)
        {
            StrmUpdater.DeleteOwnedFile(delete.Root, delete.Entry);
            delete.Manifest.Files.Remove(delete.Entry);
        }

        if (deletes.Count > 0)
        {
            StrmManifestStore.Save(filmsManifest, filmsData);
            StrmManifestStore.Save(seriesManifest, seriesData);
        }

        // Сохраняем также мигрированные InfoHash неизменённых записей.
        StrmManifestStore.Save(filmsManifest, filmsData);
        StrmManifestStore.Save(seriesManifest, seriesData);

        return new StrmSyncResult(
            created,
            updated,
            result.Planned.Count - writes.Count,
            changedPaths);
    }

    private static bool SamePath(string first, string second)
    {
        return string.Equals(
            Path.TrimEndingDirectorySeparator(first),
            Path.TrimEndingDirectorySeparator(second),
            PathComparison);
    }

    private static bool IsInside(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);

        return relative != "." &&
               !Path.IsPathRooted(relative) &&
               relative != ".." &&
               !relative.StartsWith(
                   ".." + Path.DirectorySeparatorChar,
                   PathComparison);
    }

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
}
