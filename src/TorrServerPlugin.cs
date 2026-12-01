using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Serialization;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.IO;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;

namespace TorrServer.Emby;

public class TorrServerPlugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    public static TorrServerPlugin? Instance { get; private set; }

    internal ILibraryManager LibraryManager { get; }
    internal IProviderManager ProviderManager { get; }
    internal IFileSystem FileSystem { get; }

    public TorrServerPlugin(
        IApplicationPaths applicationPaths,
        IXmlSerializer xmlSerializer,
        ILibraryManager libraryManager,
        IProviderManager providerManager,
        IFileSystem fileSystem)
        : base(applicationPaths, xmlSerializer)
    {
        LibraryManager = libraryManager;
        ProviderManager = providerManager;
        FileSystem = fileSystem;
        Instance = this;
    }

    public override string Name => "TorrServer Sync";

    public override Guid Id =>
        Guid.Parse("9a14c2f8-6c31-4f4e-9d2a-81e6a7c50b43");

    public IEnumerable<PluginPageInfo> GetPages()
    {
        var resourcePrefix = GetType().Namespace + ".Configuration.";

        return new[]
        {
            new PluginPageInfo
            {
                Name = "TorrServerEmby",
                DisplayName = "TorrServer Sync",
                EmbeddedResourcePath = resourcePrefix + "TorrServerEmby.html",
                EnableInMainMenu = true,
                IsMainConfigPage = true
            },
            new PluginPageInfo
            {
                Name = "TorrServerEmbyjs",
                EmbeddedResourcePath = resourcePrefix + "TorrServerEmby.js"
            }
        };
    }
}
