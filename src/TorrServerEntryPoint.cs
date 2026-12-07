using System.Threading;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;

namespace TorrServer.Emby;

public sealed class TorrServerEntryPoint : MediaBrowser.Controller.Plugins.IServerEntryPoint
{
    public static TorrServerEntryPoint? Instance { get; private set; }

    private readonly SemaphoreSlim _running = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly object _taskLock = new();
    private readonly HashSet<string> _pendingMetadataRefresh = new(StringComparer.Ordinal);
    private Timer? _timer;
    private Task? _activeTask;
    private bool _subscribed;

    public void Run()
    {
        var plugin = TorrServerPlugin.Instance
            ?? throw new InvalidOperationException("TorrServerPlugin не инициализирован.");

        Instance = this;
        Directory.CreateDirectory(plugin.DataFolderPath);

        plugin.LibraryManager.ItemRemoved += OnItemRemoved;
        plugin.LibraryManager.ItemAdded += OnItemAdded;
        _subscribed = true;

        var minutes = Math.Clamp(plugin.Configuration.SyncIntervalMinutes, 1, 1440);

        _timer = new Timer(
            OnTimer,
            null,
            TimeSpan.Zero,
            TimeSpan.FromMinutes(minutes));

        Console.WriteLine($"[TorrServer] Планировщик запущен: {minutes} мин.");
        Console.WriteLine("[TorrServer] Обработчик удаления элементов Emby подключён.");
    }

    private void OnItemAdded(object? sender, ItemChangeEventArgs e)
    {
        try
        {
            var plugin = TorrServerPlugin.Instance;
            var item = e.Item;

            if (plugin is null ||
                item is null ||
                item.IsVirtualItem ||
                string.IsNullOrWhiteSpace(item.Path))
                return;

            var store = new EmbyRemovalStore(
                Path.Combine(plugin.DataFolderPath, "removed-items.json"));

            var cleared = store.ClearRemovedPath(
                item.Path,
                item is MediaBrowser.Controller.Entities.Folder,
                plugin.Configuration.FilmsPath,
                plugin.Configuration.SeriesPath);

            if (cleared > 0)
            {
                Console.WriteLine(
                    $"[TorrServer] Повторное добавление Emby: снято блокировок {cleared}: {item.Path}");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine(
                $"[TorrServer] Не удалось снять блокировку повторно добавленного элемента: {ex}");
        }
    }

    private void OnItemRemoved(object? sender, ItemChangeEventArgs e)
    {
        try
        {
            var plugin = TorrServerPlugin.Instance;
            var item = e.Item;

            if (plugin is null ||
                item is null ||
                item.IsVirtualItem ||
                string.IsNullOrWhiteSpace(item.Path))
                return;

            var store = new EmbyRemovalStore(
                Path.Combine(plugin.DataFolderPath, "removed-items.json"));

            if (store.Enqueue(
                item.Path,
                item is MediaBrowser.Controller.Entities.Folder,
                plugin.Configuration.FilmsPath,
                plugin.Configuration.SeriesPath))
            {
                Console.WriteLine(
                    $"[TorrServer] Emby сообщил об удалении: {item.Path}");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine(
                $"[TorrServer] Не удалось записать удаление Emby в очередь: {ex}");
        }
    }

    private void OnTimer(object? state)
    {
        TryStartSynchronization();
    }

    public string TryStartSynchronization()
    {
        lock (_taskLock)
        {
            if (_stop.IsCancellationRequested || TorrServerPlugin.Instance is null)
                return "Unavailable";

            if (!TorrServerPlugin.Instance.Configuration.Enabled)
                return "Disabled";

            if (_activeTask is { IsCompleted: false })
                return "AlreadyRunning";

            _activeTask = SynchronizeAsync();
            return "Started";
        }
    }

    private async Task SynchronizeAsync()
    {
        if (_stop.IsCancellationRequested)
            return;

        if (!await _running.WaitAsync(0))
            return;

        try
        {
            var plugin = TorrServerPlugin.Instance;
            if (plugin is null || _stop.IsCancellationRequested)
                return;

            var config = plugin.Configuration;
            if (!config.Enabled)
                return;

            Directory.CreateDirectory(plugin.DataFolderPath);

            var filmsManifest = Path.Combine(
                plugin.DataFolderPath, "films-manifest.json");
            var seriesManifest = Path.Combine(
                plugin.DataFolderPath, "series-manifest.json");

            using var client = new TorrServerClient(config.TorrServerUrl);

            var removalStore = new EmbyRemovalStore(
                Path.Combine(plugin.DataFolderPath, "removed-items.json"));

            // Сначала обрабатываем удаления, накопленные от Emby.
            var removedCount = await removalStore.ProcessAsync(
                config.FilmsPath,
                config.SeriesPath,
                filmsManifest,
                seriesManifest,
                client,
                _stop.Token);

            if (_stop.IsCancellationRequested)
                return;

            var planner = new MediaPlanner();
            var result = await planner.BuildAsync(client, config, _stop.Token);

            if (_stop.IsCancellationRequested)
                return;

            // Удалённые Emby пути не должны попасть обратно в план.
            var filtered = removalStore.FilterPlan(result);

            if (result.Planned.Count == 0)
            {
                await RefreshChangedItemsAsync(
                    plugin, Array.Empty<string>(), _stop.Token);

                Console.WriteLine(
                    $"[TorrServer] План пуст после фильтрации. " +
                    $"Удалений Emby обработано: {removedCount}, " +
                    $"путей исключено: {filtered}. Обычная синхронизация пропущена.");
                return;
            }

            var sync = StrmSyncService.Synchronize(
                result,
                config.FilmsPath,
                config.SeriesPath,
                filmsManifest,
                seriesManifest);

            var pathsToRefresh = new HashSet<string>(
                result.Planned.Keys, StringComparer.Ordinal);
            pathsToRefresh.UnionWith(sync.ChangedPaths);

            await RefreshChangedItemsAsync(
                plugin, pathsToRefresh.ToArray(), _stop.Token);

            Console.WriteLine(
                $"[TorrServer] Готово. Создано: {sync.Created}, " +
                $"обновлено: {sync.Updated}, пропущено: {sync.Skipped}. " +
                $"Удалений Emby обработано: {removedCount}, " +
                $"путей исключено из плана: {filtered}.");
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine("[TorrServer] Синхронизация отменена.");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[TorrServer] Ошибка: {ex}");
        }
        finally
        {
            _running.Release();
        }
    }

    private async Task RefreshChangedItemsAsync(
        TorrServerPlugin plugin,
        IReadOnlyList<string> paths,
        CancellationToken cancellationToken)
    {
        foreach (var path in paths)
        {
            if (!string.IsNullOrWhiteSpace(path))
                _pendingMetadataRefresh.Add(path);
        }

        var refreshed = 0;
        var notFound = 0;
        var failed = 0;

        foreach (var path in _pendingMetadataRefresh.ToArray())
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                var item = plugin.LibraryManager.FindByPath(
                    path, false, cancellationToken);

                if (item is null)
                {
                    var matches = plugin.LibraryManager.GetItemList(
                        new MediaBrowser.Controller.Entities.InternalItemsQuery
                        {
                            Path = path,
                            PathIgnoreCase = false
                        },
                        cancellationToken);

                    Console.WriteLine(
                        $"[TorrServer] Поиск по Path: '{path}', найдено: {matches.Length}");

                    if (matches.Length == 1)
                        item = matches[0];

                    if (item is null)
                    {
                        var directory = System.IO.Path.GetDirectoryName(path);

                        if (!string.IsNullOrEmpty(directory))
                        {
                            var nearby = plugin.LibraryManager.GetItemList(
                                new MediaBrowser.Controller.Entities.InternalItemsQuery
                                {
                                    PathStartsWith = directory,
                                    PathIgnoreCase = true,
                                    Limit = 1000
                                },
                                cancellationToken);

                            foreach (var candidate in nearby)
                            {
                                if (string.Equals(
                                    candidate.Path,
                                    path,
                                    StringComparison.Ordinal))
                                {
                                    item = candidate;
                                    break;
                                }
                            }

                            Console.WriteLine(
                                $"[TorrServer] Поиск по каталогу '{directory}': " +
                                $"элементов {nearby.Length}, точное совпадение: " +
                                $"{(item is null ? "нет" : item.GetType().Name)}");
                        }
                    }

                    if (item is null)
                    {
                        notFound++;
                        continue;
                    }
                }

                var streams = item.GetMediaStreams(cancellationToken);
                var hasVideo = streams.Any(stream =>
                    stream.Type == MediaStreamType.Video &&
                    stream.Width.GetValueOrDefault() > 0 &&
                    stream.Height.GetValueOrDefault() > 0);

                var metadataComplete =
                    item.Size > 0 &&
                    item.RunTimeTicks > 0 &&
                    !string.IsNullOrWhiteSpace(item.Container) &&
                    hasVideo;

                if (metadataComplete)
                {
                    _pendingMetadataRefresh.Remove(path);
                    continue;
                }

                var options = new MetadataRefreshOptions(plugin.FileSystem)
                {
                    MetadataRefreshMode = MetadataRefreshMode.FullRefresh,
                    EnableRemoteContentProbe = true,
                    ForceSave = true,
                    Recursive = false
                };

                Console.WriteLine(
                    $"[TorrServer] Диагностика Episode: Type={item.GetType().Name}; " +
                    $"Id={item.InternalId}; Path='{item.Path}'; " +
                    $"IsShortcut={item.IsShortcut}; IsCompleteMedia={item.IsCompleteMedia}; " +
                    $"IsFileProtocol={item.IsFileProtocol}; PathProtocol={item.PathProtocol}; " +
                    $"IsPlaceHolder={item.IsPlaceHolder}; Size={item.Size}; " +
                    $"RunTimeTicks={item.RunTimeTicks}; Container='{item.Container}'");

                await plugin.ProviderManager.RefreshFullItem(
                    item, options, cancellationToken);

                streams = item.GetMediaStreams(cancellationToken);
                hasVideo = streams.Any(stream =>
                    stream.Type == MediaStreamType.Video &&
                    stream.Width.GetValueOrDefault() > 0 &&
                    stream.Height.GetValueOrDefault() > 0);

                metadataComplete =
                    item.Size > 0 &&
                    item.RunTimeTicks > 0 &&
                    !string.IsNullOrWhiteSpace(item.Container) &&
                    hasVideo;

                if (metadataComplete)
                {
                    _pendingMetadataRefresh.Remove(path);
                    refreshed++;
                }
                else
                {
                    Console.WriteLine(
                        $"[TorrServer] Метаданные неполные после probe: '{path}'; " +
                        $"Size={item.Size}; RunTimeTicks={item.RunTimeTicks}; " +
                        $"Container='{item.Container}'; Video={hasVideo}");
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                failed++;
                Console.WriteLine(
                    $"[TorrServer] Ошибка обновления метаданных '{path}': {ex.Message}");
            }
        }

        Console.WriteLine(
            $"[TorrServer] Метаданные Emby: обновлено {refreshed}, " +
            $"не найдено в библиотеке {notFound}, ошибок {failed}.");
    }

    public void Dispose()
    {
        var plugin = TorrServerPlugin.Instance;

        if (_subscribed && plugin is not null)
        {
            plugin.LibraryManager.ItemRemoved -= OnItemRemoved;
            plugin.LibraryManager.ItemAdded -= OnItemAdded;
            _subscribed = false;
        }

        using var callbackDone = new ManualResetEvent(false);

        _timer?.Dispose(callbackDone);
        callbackDone.WaitOne();

        _stop.Cancel();

        Task? active;
        lock (_taskLock)
            active = _activeTask;

        try
        {
            active?.GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
        }

        if (ReferenceEquals(Instance, this))
            Instance = null;

        _stop.Dispose();
        _running.Dispose();
    }
}
