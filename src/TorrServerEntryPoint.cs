using System.Threading;
using MediaBrowser.Controller.Providers;

namespace TorrServer.Emby;

public sealed class TorrServerEntryPoint : MediaBrowser.Controller.Plugins.IServerEntryPoint
{
    private readonly SemaphoreSlim _running = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly object _taskLock = new();
    private Timer? _timer;
    private Task? _activeTask;

    public void Run()
    {
        var plugin = TorrServerPlugin.Instance
            ?? throw new InvalidOperationException("TorrServerPlugin не инициализирован.");

        var minutes = Math.Clamp(plugin.Configuration.SyncIntervalMinutes, 1, 1440);

        _timer = new Timer(
            OnTimer,
            null,
            TimeSpan.Zero,
            TimeSpan.FromMinutes(minutes));

        Console.WriteLine($"[TorrServer] Планировщик запущен: {minutes} мин.");
    }

    private void OnTimer(object? state)
    {
        lock (_taskLock)
        {
            if (_stop.IsCancellationRequested)
                return;

            if (_activeTask is { IsCompleted: false })
                return;

            _activeTask = SynchronizeAsync();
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

            using var client = new TorrServerClient(config.TorrServerUrl);
            var planner = new MediaPlanner();
            var result = await planner.BuildAsync(client, config, _stop.Token);

            if (_stop.IsCancellationRequested)
                return;

            var filmsManifest = Path.Combine(plugin.DataFolderPath, "films-manifest.json");
            var seriesManifest = Path.Combine(plugin.DataFolderPath, "series-manifest.json");

            var sync = StrmSyncService.Synchronize(
                result,
                config.FilmsPath,
                config.SeriesPath,
                filmsManifest,
                seriesManifest);

            await RefreshChangedItemsAsync(plugin, sync.ChangedPaths, _stop.Token);

            Console.WriteLine(
                $"[TorrServer] Готово. Создано: {sync.Created}, " +
                $"обновлено: {sync.Updated}, пропущено: {sync.Skipped}.");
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

    private static async Task RefreshChangedItemsAsync(
        TorrServerPlugin plugin,
        IReadOnlyList<string> paths,
        CancellationToken cancellationToken)
    {
        var refreshed = 0;
        var notFound = 0;
        var failed = 0;

        foreach (var path in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                var item = plugin.LibraryManager.FindByPath(
                    path, false, cancellationToken);

                if (item is null)
                {
                    notFound++;
                    continue;
                }

                var options = new MetadataRefreshOptions(plugin.FileSystem)
                {
                    MetadataRefreshMode = MetadataRefreshMode.Default,
                    Recursive = false
                };

                await plugin.ProviderManager.RefreshFullItem(
                    item, options, cancellationToken);

                refreshed++;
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

        _stop.Dispose();
        _running.Dispose();
    }
}
