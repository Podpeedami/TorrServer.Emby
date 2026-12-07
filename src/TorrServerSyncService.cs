using MediaBrowser.Model.Services;

namespace TorrServer.Emby;

[Route("/TorrServer/Sync", "POST")]
public sealed class TorrServerSyncRequest
{
}

public sealed class TorrServerSyncResponse
{
    public string Status { get; set; } = "";
    public string Message { get; set; } = "";
}

public sealed class TorrServerSyncService : IService
{
    public object Post(TorrServerSyncRequest request)
    {
        var entryPoint = TorrServerEntryPoint.Instance;

        if (entryPoint is null)
        {
            return new TorrServerSyncResponse
            {
                Status = "Unavailable",
                Message = "Плагин ещё не запущен."
            };
        }

        var status = entryPoint.TryStartSynchronization();

        var message = status switch
        {
            "Started" => "Синхронизация запущена.",
            "AlreadyRunning" => "Синхронизация уже выполняется.",
            "Disabled" => "Сначала включите синхронизацию в настройках плагина.",
            _ => "Не удалось запустить синхронизацию."
        };

        return new TorrServerSyncResponse
        {
            Status = status,
            Message = message
        };
    }
}
