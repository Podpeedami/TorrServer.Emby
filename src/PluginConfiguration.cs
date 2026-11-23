using MediaBrowser.Model.Plugins;

namespace TorrServer.Emby;

public class PluginConfiguration : BasePluginConfiguration
{
    public bool Enabled { get; set; } = false;
    public string TorrServerUrl { get; set; } = "http://127.0.0.1:8090";
    public string FilmsPath { get; set; } = "/tmp/TEST-TorrServer/Films";
    public string SeriesPath { get; set; } = "/tmp/TEST-TorrServer/Serial";
    public int SyncIntervalMinutes { get; set; } = 1;
}
