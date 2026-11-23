namespace TorrServer.Emby;

public sealed class StrmWriteResult
{
    public List<string> Created { get; } = new();
    public List<string> Problems { get; } = new();
    public bool Success => Problems.Count == 0;
}

public static class StrmWriter
{
    public static StrmWriteResult WriteCreateOnly(
        MediaParseResult result,
        string filmsRoot,
        string seriesRoot)
    {
        var output = new StrmWriteResult();

        if (result.Planned.Count == 0)
        {
            output.Problems.Add("План пуст. Запись запрещена.");
            return output;
        }

        if (result.Errors.Count > 0 ||
            result.Ambiguous.Count > 0)
        {
            output.Problems.Add(
                "Есть ошибки или неоднозначные результаты парсинга.");
            return output;
        }

        var conflicts = MediaPlanner.FindConflicts(result);
        if (conflicts.Count > 0)
        {
            output.Problems.Add(
                "Обнаружены конфликты путей: " +
                string.Join("; ", conflicts));
            return output;
        }

        var roots = new[]
        {
            Path.GetFullPath(filmsRoot),
            Path.GetFullPath(seriesRoot)
        };

        var planned = new List<(string Path, string Url)>();

        foreach (var (rawPath, entries) in result.Planned)
        {
            if (entries.Count == 0)
            {
                output.Problems.Add("Пустая запись: " + rawPath);
                continue;
            }

            var path = Path.GetFullPath(rawPath);
            var allowed = roots.Any(root =>
            {
                var relative = Path.GetRelativePath(root, path);
                return relative != "." &&
                       !Path.IsPathRooted(relative) &&
                       relative != ".." &&
                       !relative.StartsWith(
                           ".." + Path.DirectorySeparatorChar,
                           StringComparison.Ordinal);
            });

            if (!allowed || !path.EndsWith(
                    ".strm", StringComparison.OrdinalIgnoreCase))
            {
                output.Problems.Add("Недопустимый путь: " + path);
                continue;
            }

            var url = entries[0].Url;

            if (string.IsNullOrWhiteSpace(url) ||
                url.Contains('\r') ||
                url.Contains('\n') ||
                !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp &&
                 uri.Scheme != Uri.UriSchemeHttps))
            {
                output.Problems.Add("Недопустимый URL: " + path);
                continue;
            }

            planned.Add((path, url));
        }

        if (output.Problems.Count > 0)
            return output;

        foreach (var item in planned)
        {
            var parent = Path.GetDirectoryName(item.Path)!;

            if (File.Exists(item.Path) ||
                Directory.Exists(item.Path) ||
                File.Exists(parent))
            {
                output.Problems.Add(
                    "Файл или каталог уже существует: " + item.Path);
                continue;
            }

            for (var dir = parent; dir is not null; dir = Path.GetDirectoryName(dir))
            {
                if (Directory.Exists(dir) &&
                    (File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0)
                {
                    output.Problems.Add(
                        "Символическая ссылка в пути: " + dir);
                    break;
                }

                if (roots.Contains(dir, StringComparer.Ordinal))
                    break;
            }
        }

        if (output.Problems.Count > 0)
            return output;

        foreach (var item in planned)
        {
            var parent = Path.GetDirectoryName(item.Path)!;
            Directory.CreateDirectory(parent);

            var temp = Path.Combine(
                parent,
                ".torrserver-" + Guid.NewGuid().ToString("N") + ".tmp");

            try
            {
                using (var stream = new FileStream(
                    temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var writer = new StreamWriter(stream))
                {
                    writer.WriteLine(item.Url);
                    writer.Flush();
                    stream.Flush(true);
                }

                File.Move(temp, item.Path, false);
                output.Created.Add(item.Path);
            }
            catch (Exception ex)
            {
                output.Problems.Add(
                    "Ошибка записи " + item.Path + ": " + ex.Message);
            }
            finally
            {
                if (File.Exists(temp))
                    File.Delete(temp);
            }

            if (output.Problems.Count > 0)
                break;
        }

        return output;
    }
}
