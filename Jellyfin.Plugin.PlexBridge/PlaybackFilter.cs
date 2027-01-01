using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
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
    ITranscodeManager transcoding,
    IMediaEncoder encoder,
    IImageProcessor images) : IAsyncActionFilter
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
        Movie? movieToPrepare = null;
        var position = context.ActionArguments.TryGetValue("imageIndex", out var index) && index is int imageIndex ? imageIndex : 0;
        // Jellyfin clients load covers with a cache tag rather than an authorization header.
        if (importedItem is not null
            && context.HttpContext.User.Identity?.IsAuthenticated != true
            && context.ActionDescriptor.RouteValues.TryGetValue("controller", out var controller) && controller == "Image"
            && context.ActionDescriptor.RouteValues.TryGetValue("action", out var imageAction)
            && imageAction is "GetItemImage" or "GetItemImageByIndex" or "GetItemImage2"
            && context.ActionArguments.TryGetValue("imageType", out var type) && type is ImageType imageType
            && context.ActionArguments.TryGetValue("tag", out var tag) && tag is string imageTag
            && position >= 0
            && importedItem.GetImageInfo(imageType, position) is { IsLocalFile: true } image
            && string.Equals(images.GetImageCacheTag(importedItem, image), imageTag, StringComparison.Ordinal))
        {
            await next();
            return;
        }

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

            if (action == "GetItem" && session.Username is not null && user.HasPermission(PermissionKind.EnableMediaPlayback))
            {
                movieToPrepare = importedItem as Movie;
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
                    if (movieToPrepare is not null && item.Id == movieToPrepare.Id && encoder is PlaybackProbeCache probes)
                    {
                        probes.Prepare(movieToPrepare);
                    }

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
