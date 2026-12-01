using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TorrServer.Emby;

public sealed class StrmManifest
{
    public int Version { get; set; } = 1;
    public List<StrmManifestEntry> Files { get; set; } = new();
}

public sealed class StrmManifestEntry
{
    public string RelativePath { get; set; } = "";
    public string Url { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public string InfoHash { get; set; } = "";
}

public static class StrmManifestStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    public static string GetInfoHash(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return "";

        var query = uri.Query.TrimStart('?').Split('&');

        foreach (var item in query)
        {
            var pair = item.Split('=', 2);
            if (pair.Length != 2 ||
                !string.Equals(
                    Uri.UnescapeDataString(pair[0]),
                    "link",
                    StringComparison.OrdinalIgnoreCase))
                continue;

            var hash = Uri.UnescapeDataString(pair[1]).Trim();

            return hash.Length == 40 && hash.All(Uri.IsHexDigit)
                ? hash.ToLowerInvariant()
                : "";
        }

        return "";
    }

    public static string ComputeSha256(string content)
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }

    private static void ValidateManifest(StrmManifest manifest)
    {
        if (manifest is null || manifest.Version != 1 || manifest.Files is null)
            throw new InvalidDataException("Некорректный манифест TorrServer.");

        foreach (var entry in manifest.Files)
        {
            if (entry is null ||
                string.IsNullOrWhiteSpace(entry.RelativePath) ||
                string.IsNullOrWhiteSpace(entry.Url) ||
                string.IsNullOrWhiteSpace(entry.Sha256))
                throw new InvalidDataException("Пустая запись манифеста.");

            var relative = entry.RelativePath;

            if (relative.StartsWith("/", StringComparison.Ordinal) ||
                relative.Contains('\\') ||
                relative.Contains(':') ||
                relative.Contains('\0') ||
                !relative.EndsWith(".strm", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Недопустимый путь: " + relative);

            var segments = relative.Split('/');

            if (segments.Any(x =>
                string.IsNullOrWhiteSpace(x) || x == "." || x == ".."))
                throw new InvalidDataException("Опасный относительный путь: " + relative);

            if (!Uri.TryCreate(entry.Url, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp &&
                 uri.Scheme != Uri.UriSchemeHttps))
                throw new InvalidDataException("Недопустимый URL: " + relative);

            if (entry.Sha256.Length != 64 ||
                !entry.Sha256.All(Uri.IsHexDigit))
                throw new InvalidDataException("Некорректный SHA256: " + relative);
        }

        var duplicate = manifest.Files
            .GroupBy(x => x.RelativePath, StringComparer.Ordinal)
            .FirstOrDefault(x => x.Count() > 1);

        if (duplicate is not null)
            throw new InvalidDataException(
                "Повтор пути в манифесте: " + duplicate.Key);
    }

    public static StrmManifest Load(string path)
    {
        if (!File.Exists(path))
            return new StrmManifest();

        var json = File.ReadAllText(path);
        var manifest = JsonSerializer.Deserialize<StrmManifest>(
            json, JsonOptions);

        if (manifest is null)
            throw new InvalidDataException("Пустой манифест TorrServer.");

        ValidateManifest(manifest);

        foreach (var entry in manifest.Files)
        {
            if (string.IsNullOrWhiteSpace(entry.InfoHash))
                entry.InfoHash = GetInfoHash(entry.Url);
        }

        return manifest;
    }

    public static void Save(string path, StrmManifest manifest)
    {
        ValidateManifest(manifest);

        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath)!;

        Directory.CreateDirectory(directory);

        var temp = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";

        try
        {
            var json = JsonSerializer.Serialize(manifest, JsonOptions);

            using (var stream = new FileStream(
                temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
            {
                writer.Write(json);
                writer.Flush();
                stream.Flush(true);
            }

            File.Move(temp, fullPath, true);
        }
        finally
        {
            if (File.Exists(temp))
                File.Delete(temp);
        }
    }

    public static bool IsOwnedAndUnmodified(
        string root,
        string filePath,
        StrmManifestEntry entry)
    {
        try
        {
            var fullRoot = Path.GetFullPath(root);
            var fullFile = Path.GetFullPath(filePath);
            var relative = Path.GetRelativePath(fullRoot, fullFile);

            if (relative == "." ||
                Path.IsPathRooted(relative) ||
                relative == ".." ||
                relative.StartsWith(
                    ".." + Path.DirectorySeparatorChar,
                    StringComparison.Ordinal))
                return false;

            if (!string.Equals(
                relative, entry.RelativePath, StringComparison.Ordinal))
                return false;

            if (!File.Exists(fullFile))
                return false;

            // Проверяем сам файл и все каталоги до корня включительно.
            var attributes = File.GetAttributes(fullFile);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                return false;

            var directory = Path.GetDirectoryName(fullFile);

            while (directory is not null)
            {
                if (!Directory.Exists(directory))
                    return false;

                attributes = File.GetAttributes(directory);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    return false;

                if (string.Equals(
                    directory, fullRoot, StringComparison.Ordinal))
                    break;

                var parent = Path.GetDirectoryName(directory);
                if (parent == directory)
                    return false;

                directory = parent;
            }

            if (!string.Equals(
                directory, fullRoot, StringComparison.Ordinal))
                return false;

            var content = File.ReadAllText(fullFile);
            var actualHash = ComputeSha256(content);

            return string.Equals(
                actualHash, entry.Sha256, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            // При любой ошибке проверки файл не считается принадлежащим плагину.
            return false;
        }
    }
}
