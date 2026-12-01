using System.Text;
using System.Text.Json;

namespace TorrServer.Emby;

public sealed class EmbyRemovalStore
{
    public sealed class State
    {
        public List<RemovedPath> RemovedPaths { get; set; } = new();
        public List<string> PendingHashes { get; set; } = new();
    }

    public sealed class RemovedPath
    {
        public string Path { get; set; } = "";
        public bool IsFolder { get; set; }
    }

    private sealed record ManifestRemoval(
        string Root,
        StrmManifest Manifest,
        StrmManifestEntry Entry);

    private static readonly object StateLock = new();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly string _statePath;

    public EmbyRemovalStore(string statePath)
    {
        _statePath = Path.GetFullPath(statePath);
    }

    public bool Enqueue(
        string path,
        bool isFolder,
        string filmsRoot,
        string seriesRoot)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        var fullPath = Path.GetFullPath(path);
        var films = Path.GetFullPath(filmsRoot);
        var series = Path.GetFullPath(seriesRoot);

        if (!IsInside(films, fullPath) && !IsInside(series, fullPath))
            return false;

        lock (StateLock)
        {
            var state = LoadState();

            if (state.RemovedPaths.Any(x =>
                SamePath(x.Path, fullPath) && x.IsFolder == isFolder))
                return false;

            state.RemovedPaths.Add(new RemovedPath
            {
                Path = fullPath,
                IsFolder = isFolder
            });

            SaveState(state);
        }

        return true;
    }

    public int ClearRemovedPath(
        string path,
        bool isFolder,
        string filmsRoot,
        string seriesRoot)
    {
        if (string.IsNullOrWhiteSpace(path))
            return 0;

        var fullPath = Path.GetFullPath(path);
        var films = Path.GetFullPath(filmsRoot);
        var series = Path.GetFullPath(seriesRoot);

        if (!IsInside(films, fullPath) && !IsInside(series, fullPath))
            return 0;

        lock (StateLock)
        {
            var state = LoadState();
            var before = state.RemovedPaths.Count;

            state.RemovedPaths.RemoveAll(x =>
                SamePath(x.Path, fullPath) ||
                (isFolder && IsInside(fullPath, x.Path)));

            var removed = before - state.RemovedPaths.Count;

            if (removed > 0)
                SaveState(state);

            return removed;
        }
    }

    public int FilterPlan(MediaParseResult result)
    {
        lock (StateLock)
        {
            var state = LoadState();
            var before = state.RemovedPaths.Count;

            // Если путь снова появился в актуальном плане TorrServer,
            // считаем это повторным добавлением и снимаем старую блокировку.
            state.RemovedPaths.RemoveAll(removed =>
                result.Planned.Keys.Any(path => Matches(removed, path)));

            var restored = before - state.RemovedPaths.Count;

            if (restored > 0)
                SaveState(state);

            return 0;
        }
    }

    public async Task<int> ProcessAsync(
        string filmsRoot,
        string seriesRoot,
        string filmsManifestPath,
        string seriesManifestPath,
        TorrServerClient client,
        CancellationToken cancellationToken)
    {
        var films = Path.GetFullPath(filmsRoot);
        var series = Path.GetFullPath(seriesRoot);

        var filmsData = StrmManifestStore.Load(filmsManifestPath);
        var seriesData = StrmManifestStore.Load(seriesManifestPath);

        List<RemovedPath> removedPaths;
        lock (StateLock)
            removedPaths = LoadState().RemovedPaths.ToList();

        var removals = new List<ManifestRemoval>();

        AddMatches(films, filmsData, removedPaths, removals);
        AddMatches(series, seriesData, removedPaths, removals);

        // Сначала проверяем все файлы. До завершения проверок ничего не удаляем.
        foreach (var removal in removals)
            StrmUpdater.ValidateDeleteTarget(removal.Root, removal.Entry);

        // Сохраняем InfoHash в очереди до удаления файлов и изменения манифестов.
        lock (StateLock)
        {
            var state = LoadState();

            foreach (var removal in removals)
            {
                var hash = GetHash(removal.Entry);
                if (hash.Length == 40 &&
                    !state.PendingHashes.Contains(hash, StringComparer.OrdinalIgnoreCase))
                    state.PendingHashes.Add(hash);
            }

            SaveState(state);
        }

        foreach (var removal in removals)
        {
            StrmUpdater.DeleteOwnedFile(removal.Root, removal.Entry);
            removal.Manifest.Files.Remove(removal.Entry);
        }

        if (removals.Any(x => ReferenceEquals(x.Manifest, filmsData)))
            StrmManifestStore.Save(filmsManifestPath, filmsData);

        if (removals.Any(x => ReferenceEquals(x.Manifest, seriesData)))
            StrmManifestStore.Save(seriesManifestPath, seriesData);

        var remainingEntries = filmsData.Files
            .Concat(seriesData.Files)
            .ToList();

        List<string> pending;
        lock (StateLock)
            pending = LoadState().PendingHashes.ToList();

        foreach (var hash in pending)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var stillReferenced = remainingEntries.Any(entry =>
                string.Equals(
                    GetHash(entry), hash, StringComparison.OrdinalIgnoreCase));

            if (stillReferenced)
            {
                CompleteHash(hash);
                Console.WriteLine(
                    $"[TorrServer] Торрент {hash}: оставлена другая ссылка в медиатеке.");
                continue;
            }

            try
            {
                await client.RemoveTorrentAsync(hash, cancellationToken);
                CompleteHash(hash);

                Console.WriteLine(
                    $"[TorrServer] Торрент удалён после удаления последней ссылки: {hash}");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Console.WriteLine(
                    $"[TorrServer] Не удалось удалить торрент {hash}; повторим позже: {ex.Message}");
            }
        }

        return removals.Count;
    }

    private static void AddMatches(
        string root,
        StrmManifest manifest,
        List<RemovedPath> removedPaths,
        List<ManifestRemoval> result)
    {
        foreach (var entry in manifest.Files)
        {
            var fullPath = Path.GetFullPath(Path.Combine(
                root,
                entry.RelativePath.Replace('/', Path.DirectorySeparatorChar)));

            if (removedPaths.Any(x => Matches(x, fullPath)))
                result.Add(new ManifestRemoval(root, manifest, entry));
        }
    }

    private static string GetHash(StrmManifestEntry entry)
    {
        var hash = string.IsNullOrWhiteSpace(entry.InfoHash)
            ? StrmManifestStore.GetInfoHash(entry.Url)
            : entry.InfoHash.Trim();

        return hash.Length == 40 && hash.All(Uri.IsHexDigit)
            ? hash.ToLowerInvariant()
            : "";
    }

    private void CompleteHash(string hash)
    {
        lock (StateLock)
        {
            var state = LoadState();
            state.PendingHashes.RemoveAll(x =>
                string.Equals(x, hash, StringComparison.OrdinalIgnoreCase));
            SaveState(state);
        }
    }

    private State LoadState()
    {
        if (!File.Exists(_statePath))
            return new State();

        var state = JsonSerializer.Deserialize<State>(
            File.ReadAllText(_statePath), JsonOptions)
            ?? throw new InvalidDataException("Повреждён файл очереди удалений.");

        state.RemovedPaths ??= new List<RemovedPath>();
        state.PendingHashes ??= new List<string>();
        return state;
    }

    private void SaveState(State state)
    {
        var directory = Path.GetDirectoryName(_statePath)!;
        Directory.CreateDirectory(directory);

        var temp = _statePath + "." + Guid.NewGuid().ToString("N") + ".tmp";

        try
        {
            var json = JsonSerializer.Serialize(state, JsonOptions);

            using (var stream = new FileStream(
                temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
            {
                writer.Write(json);
                writer.Flush();
                stream.Flush(true);
            }

            File.Move(temp, _statePath, true);
        }
        finally
        {
            if (File.Exists(temp))
                File.Delete(temp);
        }
    }

    private static bool Matches(RemovedPath removed, string candidate)
    {
        var path = Path.GetFullPath(candidate);

        if (SamePath(removed.Path, path))
            return true;

        if (!removed.IsFolder)
            return false;

        var prefix = Path.TrimEndingDirectorySeparator(removed.Path)
            + Path.DirectorySeparatorChar;

        return path.StartsWith(prefix, PathComparison);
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

    private static bool SamePath(string first, string second)
    {
        return string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(first)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(second)),
            PathComparison);
    }

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
}
