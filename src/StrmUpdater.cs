namespace TorrServer.Emby;

public enum StrmUpdateAction
{
    Created,
    Updated
}

public sealed record StrmUpdateResult(string Path, StrmUpdateAction Action);

public static class StrmUpdater
{
    public static void ValidateTarget(
        string root,
        string relativePath,
        StrmManifest manifest)
    {
        if (manifest is null || manifest.Files is null)
            throw new InvalidDataException("Некорректный манифест.");

        if (string.IsNullOrWhiteSpace(relativePath) ||
            relativePath.StartsWith("/", StringComparison.Ordinal) ||
            relativePath.Contains('\\') ||
            relativePath.Contains(':') ||
            relativePath.Contains('\0') ||
            !relativePath.EndsWith(".strm", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Недопустимый относительный путь.");

        var segments = relativePath.Split('/');
        if (segments.Any(x =>
            string.IsNullOrWhiteSpace(x) || x == "." || x == ".."))
            throw new InvalidDataException("Опасный относительный путь.");

        var duplicate = manifest.Files
            .GroupBy(x => x.RelativePath, StringComparer.Ordinal)
            .FirstOrDefault(x => x.Count() > 1);

        if (duplicate is not null)
            throw new InvalidDataException("Повтор пути: " + duplicate.Key);

        var fullRoot = Path.GetFullPath(root);

        if (!Directory.Exists(fullRoot))
            throw new DirectoryNotFoundException("Корень не существует: " + fullRoot);

        // Проверяем корень и всех его родителей.
        var current = fullRoot;
        while (!string.IsNullOrEmpty(current))
        {
            if (!Directory.Exists(current))
                throw new DirectoryNotFoundException(
                    "Каталог в цепочке корня не существует: " + current);

            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException(
                    "Символическая ссылка в цепочке корня: " + current);

            var parent = Path.GetDirectoryName(current);
            if (string.Equals(parent, current, StringComparison.Ordinal))
                break;
            current = parent;
        }

        var fullPath = segments.Aggregate(
            fullRoot, Path.Combine);
        fullPath = Path.GetFullPath(fullPath);

        var relativeCheck = Path.GetRelativePath(fullRoot, fullPath);
        if (relativeCheck == "." ||
            Path.IsPathRooted(relativeCheck) ||
            relativeCheck == ".." ||
            relativeCheck.StartsWith(
                ".." + Path.DirectorySeparatorChar,
                OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal))
            throw new InvalidDataException("Путь выходит за пределы корня.");

        var existingEntry = manifest.Files.SingleOrDefault(
            x => string.Equals(
                x.RelativePath, relativePath, StringComparison.Ordinal));

        var directory = fullRoot;

        foreach (var segment in segments.Take(segments.Length - 1))
        {
            directory = Path.Combine(directory, segment);

            if (File.Exists(directory))
                throw new IOException("Файл вместо каталога: " + directory);

            if (Directory.Exists(directory) &&
                (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Символическая ссылка: " + directory);
        }

        if (Directory.Exists(fullPath))
            throw new IOException("Вместо файла существует каталог: " + fullPath);

        if (File.Exists(fullPath))
        {
            if (existingEntry is null)
                throw new IOException("Отказ перезаписывать чужой файл: " + fullPath);

            if (!StrmManifestStore.IsOwnedAndUnmodified(
                fullRoot, fullPath, existingEntry))
                throw new IOException(
                    "Файл изменён вручную или небезопасен: " + fullPath);
        }
        else if (existingEntry is not null)
        {
            throw new IOException("Файл из манифеста отсутствует: " + fullPath);
        }
    }

    public static void ValidateDeleteTarget(
        string root,
        StrmManifestEntry entry)
    {
        if (entry is null || string.IsNullOrWhiteSpace(entry.RelativePath))
            throw new InvalidDataException("Некорректная запись удаления.");

        var relative = entry.RelativePath;
        var segments = relative.Split('/');

        if (relative.StartsWith("/", StringComparison.Ordinal) ||
            relative.Contains('\\') ||
            relative.Contains(':') ||
            relative.Contains('\0') ||
            !relative.EndsWith(".strm", StringComparison.OrdinalIgnoreCase) ||
            segments.Any(x => string.IsNullOrWhiteSpace(x) || x == "." || x == ".."))
            throw new InvalidDataException("Опасный путь удаления: " + relative);

        var fullRoot = Path.GetFullPath(root);
        if (!Directory.Exists(fullRoot))
            throw new DirectoryNotFoundException(fullRoot);

        var current = fullRoot;
        while (!string.IsNullOrEmpty(current))
        {
            if (!Directory.Exists(current) ||
                (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Небезопасная цепочка корня: " + current);

            var parent = Path.GetDirectoryName(current);
            if (string.Equals(parent, current, StringComparison.Ordinal))
                break;
            current = parent;
        }

        var fullPath = Path.GetFullPath(
            segments.Aggregate(fullRoot, Path.Combine));
        var check = Path.GetRelativePath(fullRoot, fullPath);

        if (check == "." || Path.IsPathRooted(check) || check == ".." ||
            check.StartsWith(".." + Path.DirectorySeparatorChar,
                OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal))
            throw new InvalidDataException("Путь удаления выходит за корень.");

        current = fullRoot;
        foreach (var segment in segments.Take(segments.Length - 1))
        {
            current = Path.Combine(current, segment);

            if (File.Exists(current))
                throw new IOException("Файл вместо каталога: " + current);

            if (Directory.Exists(current) &&
                (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Символическая ссылка: " + current);
        }

        if (Directory.Exists(fullPath))
            throw new IOException("Вместо удаляемого файла существует каталог: " + fullPath);

        if (File.Exists(fullPath))
        {
            if (!StrmManifestStore.IsOwnedAndUnmodified(fullRoot, fullPath, entry))
                throw new IOException("Файл изменён или небезопасен: " + fullPath);
        }
        else
        {
            try
            {
                if ((File.GetAttributes(fullPath) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Символическая ссылка: " + fullPath);
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    public static bool DeleteOwnedFile(string root, StrmManifestEntry entry)
    {
        ValidateDeleteTarget(root, entry);

        var fullPath = Path.Combine(
            Path.GetFullPath(root),
            entry.RelativePath.Replace('/', Path.DirectorySeparatorChar));

        if (!File.Exists(fullPath))
            return false;

        File.Delete(fullPath);
        return true;
    }

    public static StrmUpdateResult WriteOrUpdate(
        string root,
        string relativePath,
        string url,
        StrmManifest manifest)
    {
        if (manifest is null || manifest.Files is null)
            throw new InvalidDataException("Некорректный манифест.");

        if (string.IsNullOrWhiteSpace(relativePath) ||
            relativePath.StartsWith("/", StringComparison.Ordinal) ||
            relativePath.Contains('\\') ||
            relativePath.Contains(':') ||
            relativePath.Contains('\0') ||
            !relativePath.EndsWith(".strm", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Недопустимый относительный путь.");

        var segments = relativePath.Split('/');
        if (segments.Any(x => string.IsNullOrWhiteSpace(x) || x == "." || x == ".."))
            throw new InvalidDataException("Опасный относительный путь.");

        if (string.IsNullOrWhiteSpace(url) ||
            url.Contains('\r') || url.Contains('\n') ||
            !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp &&
             uri.Scheme != Uri.UriSchemeHttps))
            throw new InvalidDataException("Недопустимый URL.");

        var duplicate = manifest.Files
            .GroupBy(x => x.RelativePath, StringComparer.Ordinal)
            .FirstOrDefault(x => x.Count() > 1);

        if (duplicate is not null)
            throw new InvalidDataException("Повтор пути: " + duplicate.Key);

        var fullRoot = Path.GetFullPath(root);

        if (!Directory.Exists(fullRoot))
            throw new DirectoryNotFoundException("Корень не существует: " + fullRoot);

        // Проверяем корень и всю цепочку родительских каталогов.
        var current = fullRoot;

        while (!string.IsNullOrEmpty(current))
        {
            if (!Directory.Exists(current))
                throw new DirectoryNotFoundException(
                    "Каталог в цепочке корня не существует: " + current);

            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException(
                    "Символическая ссылка в цепочке корня: " + current);

            var ancestor = Path.GetDirectoryName(current);

            if (string.Equals(ancestor, current, StringComparison.Ordinal))
                break;

            current = ancestor;
        }

        var fullPath = segments.Aggregate(
            fullRoot, (current, segment) => Path.Combine(current, segment));

        fullPath = Path.GetFullPath(fullPath);

        var relativeCheck = Path.GetRelativePath(fullRoot, fullPath);

        if (relativeCheck == "." ||
            Path.IsPathRooted(relativeCheck) ||
            relativeCheck == ".." ||
            relativeCheck.StartsWith(
                ".." + Path.DirectorySeparatorChar,
                StringComparison.Ordinal))
            throw new InvalidDataException("Путь выходит за пределы корня.");

        var existingEntry = manifest.Files.SingleOrDefault(
            x => string.Equals(
                x.RelativePath, relativePath, StringComparison.Ordinal));

        var targetExists = File.Exists(fullPath) || Directory.Exists(fullPath);
        var isUpdate = false;

        if (targetExists)
        {
            if (Directory.Exists(fullPath) || existingEntry is null)
                throw new IOException("Отказ перезаписывать чужой файл: " + fullPath);

            if (!StrmManifestStore.IsOwnedAndUnmodified(
                fullRoot, fullPath, existingEntry))
                throw new IOException("Файл изменён вручную или небезопасен: " + fullPath);

            isUpdate = true;
        }
        else if (existingEntry is not null)
        {
            throw new IOException("Файл из манифеста отсутствует: " + fullPath);
        }

        var parent = Path.GetDirectoryName(fullPath)!;
        var currentDirectory = fullRoot;

        foreach (var segment in segments.Take(segments.Length - 1))
        {
            currentDirectory = Path.Combine(currentDirectory, segment);

            if (File.Exists(currentDirectory))
                throw new IOException("Файл вместо каталога: " + currentDirectory);

            if (!Directory.Exists(currentDirectory))
                Directory.CreateDirectory(currentDirectory);

            if ((File.GetAttributes(currentDirectory) &
                 FileAttributes.ReparsePoint) != 0)
                throw new IOException("Символическая ссылка: " + currentDirectory);
        }

        var content = url + "\n";
        var temp = Path.Combine(
            parent, ".torrserver-" + Guid.NewGuid().ToString("N") + ".tmp");

        try
        {
            using (var stream = new FileStream(
                temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(
                stream, new System.Text.UTF8Encoding(false)))
            {
                writer.Write(content);
                writer.Flush();
                stream.Flush(true);
            }

            File.Move(temp, fullPath, isUpdate);
        }
        finally
        {
            if (File.Exists(temp))
                File.Delete(temp);
        }

        var hash = StrmManifestStore.ComputeSha256(content);

        if (existingEntry is null)
        {
            manifest.Files.Add(new StrmManifestEntry
            {
                RelativePath = relativePath,
                Url = url,
                Sha256 = hash,
                InfoHash = StrmManifestStore.GetInfoHash(url)
            });
        }
        else
        {
            existingEntry.Url = url;
            existingEntry.Sha256 = hash;
            existingEntry.InfoHash = StrmManifestStore.GetInfoHash(url);
        }

        return new StrmUpdateResult(
            fullPath,
            isUpdate ? StrmUpdateAction.Updated : StrmUpdateAction.Created);
    }
}
