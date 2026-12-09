using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.PlexBridge;

/// <summary>Synchronizes the selected Plex libraries on Jellyfin's task schedule.</summary>
public sealed class SyncTask(IServiceProvider services) : IScheduledTask
{
    /// <inheritdoc />
    public string Name => "Plex-Bibliotheken aktualisieren";

    internal const string TaskKey = "PlexBridgeSync";

    /// <inheritdoc />
    public string Key => TaskKey;

    /// <inheritdoc />
    public string Description => "Aktualisiert Filme und Serien der ausgewählten Plex-Bibliotheken.";

    /// <inheritdoc />
    public string Category => "Plex Bridge";

    /// <inheritdoc />
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() =>
        [new TaskTriggerInfo { Type = TaskTriggerInfoType.IntervalTrigger, IntervalTicks = TimeSpan.FromHours(6).Ticks }];

    /// <inheritdoc />
    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var session = services.GetRequiredService<PlexSession>();
        var port = services.GetRequiredService<PlaybackProxy>().Port;
        if (port == 0 || !await session.Gate.WaitAsync(0, cancellationToken))
        {
            return;
        }

        try
        {
            if (session.Username is not null)
            {
                await services.GetRequiredService<PlexLibrary>().Sync(port, progress, cancellationToken);
            }
        }
        finally
        {
            session.Gate.Release();
        }
    }
}
