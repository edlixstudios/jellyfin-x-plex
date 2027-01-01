using System.Net;
using System.Net.Sockets;
using MediaBrowser.Controller;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.PlexBridge;

/// <summary>Registers the integration with the Jellyfin host.</summary>
public sealed class Registration : IPluginServiceRegistrator
{
    /// <inheritdoc />
    public void RegisterServices(IServiceCollection services, IServerApplicationHost applicationHost)
    {
        services.AddSingleton<BridgeStorage>();
        services.AddSingleton<PlexClient>();
        services.AddSingleton<PlexSession>();
        services.AddSingleton<PlexLibrary>();
        services.AddSingleton<PlaybackProxy>();
        services.AddHostedService(provider => provider.GetRequiredService<PlaybackProxy>());
        services.AddScoped<PlaybackFilter>();
        services.Configure<MvcOptions>(options => options.Filters.AddService<PlaybackFilter>());
        var mediaEncoder = services.LastOrDefault(service => !service.IsKeyedService
            && service.ServiceType == typeof(IMediaEncoder));
        if (mediaEncoder is { ImplementationType: { } encoder, Lifetime: ServiceLifetime.Singleton })
        {
            services.Remove(mediaEncoder);
            services.AddKeyedSingleton(typeof(IMediaEncoder), typeof(PlaybackProbeCache), encoder);
            services.AddSingleton<IMediaEncoder, PlaybackProbeCache>();
        }

        services.AddHttpClient(PlexClient.ClientName, client =>
        {
            client.Timeout = Timeout.InfiniteTimeSpan;
            client.MaxResponseContentBufferSize = 32 * 1024 * 1024;
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(4),
            ConnectCallback = Connect
        }).RedactLoggedHeaders(["X-Plex-Token"]);
    }

    private static async ValueTask<Stream> Connect(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var destination = context.DnsEndPoint;
        EndPoint endpoint = destination;
        if (destination.Host.EndsWith(".plex.direct", StringComparison.OrdinalIgnoreCase))
        {
            var hostLabel = destination.Host.Split('.')[0];
            var resolved = await Dns.GetHostAddressesAsync(destination.Host, cancellationToken);
            var expected = Array.Find(resolved, address =>
                string.Equals(PlexClient.AddressLabel(address), hostLabel, StringComparison.OrdinalIgnoreCase));
            if (expected is null)
            {
                throw new HttpRequestException("Plex-Adresse stimmt nicht mit ihrem DNS-Eintrag überein.");
            }

            endpoint = new IPEndPoint(expected, destination.Port);
        }

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(endpoint, cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
