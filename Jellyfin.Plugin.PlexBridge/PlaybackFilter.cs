using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.MediaInfo;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Jellyfin.Plugin.PlexBridge;

internal sealed class PlaybackFilter(
    BridgeStorage storage,
    PlaybackProxy proxy,
    PlexSession session,
    ILibraryManager library,
    IUserManager users,
    ITranscodeManager transcoding) : IAsyncActionFilter
{
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var request = context.HttpContext.Request;
        var routeItem = ParseId(context.RouteData.Values.GetValueOrDefault("itemId")?.ToString());
        var sourceId = ParseId(request.Query["mediaSourceId"].ToString());
        var playSession = request.Query["playSessionId"].ToString();
        var jobSource = playSession.Length == 0 ? null : transcoding.GetTranscodingJob(playSession)?.MediaSource;
        var importedItem = GetImported(routeItem);
        var importedSource = GetImported(sourceId);
        var importedJob = GetImported(ParseId(jobSource?.Id));
        if (importedItem is not null || importedSource is not null || importedJob is not null || proxy.IsPlaybackPath(jobSource?.Path))
        {
            var principal = context.HttpContext.User;
            var userId = GetUserId(principal);
            var user = principal.Identity?.IsAuthenticated == true && userId != Guid.Empty
                ? users.GetUserById(userId) : null;
            if (user is null
                || importedItem is null || library.GetItemById<BaseItem>(importedItem.Id, user) is null
                || !importedItem.IsVisibleStandalone(user)
                || importedSource is not null && importedSource.Id != importedItem.Id
                || proxy.IsPlaybackPath(jobSource?.Path) && importedJob?.Id != importedItem.Id)
            {
                context.Result = new NotFoundResult();
                return;
            }

            context.ActionDescriptor.RouteValues.TryGetValue("action", out var action);
            if (action is "GetDownload" or "GetFile" or "GetHlsVideoSegmentLegacy")
            {
                context.Result = new NotFoundResult();
                return;
            }

            if (session.Username is null && action is not "GetItem")
            {
                context.Result = new NotFoundResult();
                return;
            }
        }

        var executed = await next();
        if (executed.Result is ObjectResult output)
        {
            switch (output.Value)
            {
                case PlaybackInfoResponse playback:
                    PublishSources(playback.MediaSources);
                    break;
                case BaseItemDto item:
                    PublishSources(item.MediaSources);
                    break;
                case QueryResult<BaseItemDto> items:
                    foreach (var item in items.Items)
                    {
                        PublishSources(item.MediaSources);
                    }

                    break;
            }
        }
    }

    internal static Guid GetUserId(System.Security.Claims.ClaimsPrincipal user) =>
        ParseId(user.FindFirst("Jellyfin-UserId")?.Value);

    private BaseItem? GetImported(Guid id) =>
        id != Guid.Empty && library.GetItemById<BaseItem>(id) is { } item && storage.OwnsPath(item.Path)
            ? item : null;

    private void PublishSources(IEnumerable<MediaSourceInfo>? sources)
    {
        if (sources is null)
        {
            return;
        }

        foreach (var source in sources)
        {
            if (proxy.IsPlaybackPath(source.Path))
            {
                // Clients use Jellyfin's Videos endpoints, while the server keeps its loopback input.
                source.Path = string.Empty;
                source.EncoderPath = string.Empty;
                source.Protocol = MediaProtocol.File;
                source.IsRemote = false;
            }
        }
    }

    private static Guid ParseId(string? value) => Guid.TryParse(value, out var id) ? id : Guid.Empty;
}
