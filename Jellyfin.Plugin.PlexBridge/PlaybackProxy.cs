using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PlexBridge;

internal sealed class PlaybackProxy(
    BridgeStorage storage,
    PlexSession session,
    PlexLibrary library,
    PlexClient plex,
    IHttpClientFactory clients,
    ILogger<PlaybackProxy> logger) : IHostedService
{
    private WebApplication? _app;

    internal int Port { get; private set; }

    internal bool IsPlaybackPath(string? path) =>
        Port != 0 && path?.StartsWith($"http://127.0.0.1:{Port}/plex/", StringComparison.Ordinal) == true;

    internal StreamEntry? GetPlaybackEntry(string path) =>
        IsPlaybackPath(path) && library.TryGetStream(path[(path.LastIndexOf('/') + 1)..], out var entry) ? entry : null;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, storage.ReadProxyPort()));
        var app = builder.Build();
        app.MapMethods("/plex/{id}", [HttpMethods.Get, HttpMethods.Head], Stream);
        try
        {
            await app.StartAsync(cancellationToken);
            Port = new Uri(app.Urls.Single()).Port;
            storage.WriteProxyPort(Port);
            _app = app;
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException)
        {
            Port = 0;
            await app.DisposeAsync();
            logger.LogError("Der lokale Plex-Wiedergabe-Endpunkt konnte nicht gestartet werden ({ErrorType}).",
                exception.GetType().Name);
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_app is not null)
        {
            await _app.StopAsync(cancellationToken);
            await _app.DisposeAsync();
        }

        Port = 0;
    }

    private async Task Stream(HttpContext context, string id)
    {
        if (!string.Equals(context.Request.Host.Host, "127.0.0.1", StringComparison.Ordinal)
            || context.Request.Host.Port != Port || session.Username is null
            || !library.TryGetStream(id, out var entry) || entry is null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        using var headersDeadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        headersDeadline.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            var server = await session.GetConnection(entry.ServerId, headersDeadline.Token);
            if (server is null || session.Username is null || !library.TryGetStream(id, out _))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            var isHead = HttpMethods.IsHead(context.Request.Method);
            using var request = plex.CreatePartRequest(server, entry.PartPath, isHead ? HttpMethod.Head : HttpMethod.Get);
            if (context.Request.Headers.TryGetValue("Range", out var value))
            {
                if (!RangeHeaderValue.TryParse(value, out var range) || range.Unit != "bytes" || range.Ranges.Count != 1)
                {
                    context.Response.StatusCode = StatusCodes.Status416RangeNotSatisfiable;
                    return;
                }

                request.Headers.Range = range;
            }

            using var client = clients.CreateClient(PlexClient.ClientName);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headersDeadline.Token);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                session.InvalidateConnection(entry.ServerId);
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.PartialContent or HttpStatusCode.RequestedRangeNotSatisfiable))
            {
                context.Response.StatusCode = response.StatusCode == HttpStatusCode.NotFound
                    ? StatusCodes.Status404NotFound : StatusCodes.Status502BadGateway;
                return;
            }

            context.Response.StatusCode = (int)response.StatusCode;
            if (response.Content.Headers.ContentRange is { } contentRange)
            {
                context.Response.Headers.ContentRange = contentRange.ToString();
            }

            if (response.Headers.AcceptRanges.Contains("bytes"))
            {
                context.Response.Headers.AcceptRanges = "bytes";
            }

            if (response.Content.Headers.ContentLength is long length)
            {
                context.Response.ContentLength = length;
            }

            context.Response.ContentType = response.Content.Headers.ContentType?.ToString() ?? "application/octet-stream";
            if (!isHead)
            {
                await using var body = await response.Content.ReadAsStreamAsync(context.RequestAborted);
                await body.CopyToAsync(context.Response.Body, context.RequestAborted);
            }
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // Jellyfin stopped reading the stream.
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or IOException or TimeoutException or OperationCanceledException)
        {
            if (context.Response.HasStarted)
            {
                context.Abort();
            }
            else
            {
                context.Response.ContentLength = null;
                context.Response.StatusCode = StatusCodes.Status502BadGateway;
            }
        }
    }
}
