using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.PlexBridge;

/// <summary>Exposes the Plex integration in Jellyfin's administration dashboard.</summary>
public sealed class Plugin(IApplicationPaths paths, IXmlSerializer serializer)
    : BasePlugin<BasePluginConfiguration>(paths, serializer), IHasWebPages
{
    internal const string PluginId = "ce0e6185-84e2-4c7f-b0a2-fac57204ac6c";

    /// <inheritdoc />
    public override Guid Id => Guid.Parse(PluginId);

    /// <inheritdoc />
    public override string Name => "Plex Bridge";

    /// <inheritdoc />
    public override string Description => "Plex-Filme und -Serien in Jellyfin ansehen.";

    /// <inheritdoc />
    public IEnumerable<PluginPageInfo> GetPages()
    {
        yield return new PluginPageInfo
        {
            Name = "PlexBridge",
            EmbeddedResourcePath = "Jellyfin.Plugin.PlexBridge.Configuration.config.html"
        };
    }
}
