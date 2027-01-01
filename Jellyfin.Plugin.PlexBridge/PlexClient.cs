using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.PlexBridge;

internal sealed partial class PlexClient(IHttpClientFactory clients, BridgeStorage storage)
{
    internal const string Product = "Plex Bridge for Jellyfin";
    internal const string ClientName = "PlexBridge";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        NumberHandling = JsonNumberHandling.AllowReadingFromString
    };

    internal async Task<PlexPin> StartLogin(CancellationToken cancellationToken) =>
        await Read<PlexPin>(HttpMethod.Post, new Uri("https://plex.tv/api/v2/pins?strong=true"), null, cancellationToken);

    internal Uri GetLoginUrl(PlexPin pin) => new(
        $"https://app.plex.tv/auth#?clientID={storage.ClientId}&code={Uri.EscapeDataString(pin.Code)}&context%5Bdevice%5D%5Bproduct%5D={Uri.EscapeDataString(Product)}");

    internal async Task<PlexPin> CheckLogin(int id, CancellationToken cancellationToken) =>
        await Read<PlexPin>(HttpMethod.Get, new Uri($"https://plex.tv/api/v2/pins/{id}"), null, cancellationToken);

    internal async Task<PlexAccount> GetAccount(string token, CancellationToken cancellationToken) =>
        await Read<PlexAccount>(HttpMethod.Get, new Uri("https://plex.tv/api/v2/user"), token, cancellationToken);

    internal async Task<PlexResource[]> Discover(string token, CancellationToken cancellationToken) =>
        (await Read<PlexResource[]>(HttpMethod.Get, new Uri("https://clients.plex.tv/api/v2/resources?includeHttps=1&includeRelay=0&includeIPv6=1"), token, cancellationToken))
            .Where(resource => resource.Provides.Split(',').Contains("server", StringComparer.Ordinal)
                && IsId(resource.ClientIdentifier) && !string.IsNullOrEmpty(resource.AccessToken))
            .ToArray();

    internal async Task<ServerConnection> Connect(PlexResource resource, CancellationToken cancellationToken)
    {
        foreach (var address in resource.Connections.OrderByDescending(connection => connection.Local))
        {
            if (!TryGetOrigin(address, resource.Owned, out var origin))
            {
                continue;
            }

            try
            {
                var response = await Read<PlexEnvelope>(
                    HttpMethod.Get, new Uri(origin, "/identity"), null, cancellationToken);
                if (response.MediaContainer.MachineIdentifier == resource.ClientIdentifier)
                {
                    return new ServerConnection(origin, resource.AccessToken);
                }
            }
            catch (Exception exception) when (exception is HttpRequestException or JsonException or TimeoutException)
            {
                // Plex may advertise multiple routes for a server. Try the next secure route.
            }
        }

        throw new HttpRequestException("Kein erreichbarer HTTPS-Zugang zu Plex Media Server.");
    }

    internal async Task<PlexSection[]> GetSections(ServerConnection server, CancellationToken cancellationToken) =>
        (await GetContainer(server, "/library/sections", cancellationToken)).Directory
            .Where(section => section.Type is "movie" or "show" && IsId(section.Key))
            .ToArray();

    internal async Task<string?> GetCurrentPart(ServerConnection server, string sectionId, string ratingKey,
        CancellationToken cancellationToken)
    {
        var metadata = await GetContainer(server, $"/library/metadata/{ratingKey}", cancellationToken);
        return metadata.Metadata is [var item] && item.RatingKey == ratingKey
            && (item.LibrarySectionId ?? metadata.LibrarySectionId)?.ToString(CultureInfo.InvariantCulture) == sectionId
            ? SelectPart(item) : null;
    }

    // shortcut: one complete Plex version per item, extend when multipart playback is supported.
    internal static string? SelectPart(PlexItem item) =>
        item.Media?.FirstOrDefault(media => media.Part is [{ Key: { } path }] && IsPartPath(path))?.Part?[0].Key;

    internal async Task<PlexItem[]> GetItems(ServerConnection server, string section, int type, CancellationToken cancellationToken)
    {
        const int pageSize = 100;
        var items = new List<PlexItem>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        for (var start = 0; ; start = items.Count)
        {
            var page = await GetContainer(server,
                $"/library/sections/{section}/all?type={type}&X-Plex-Container-Start={start}&X-Plex-Container-Size={pageSize}",
                cancellationToken);
            if (page.Size is null || page.Size != page.Metadata.Length
                || page.Offset is not null && page.Offset != start
                || page.Metadata.Any(item => !IsId(item.RatingKey) || !ids.Add(item.RatingKey)))
            {
                throw new JsonException("Unvollständige Antwort für eine Plex-Bibliothek.");
            }

            items.AddRange(page.Metadata);
            if (page.TotalSize is int total && (items.Count > total || items.Count < total && page.Size == 0))
            {
                throw new JsonException("Unvollständige Plex-Seitennavigation.");
            }

            if (page.TotalSize is int count ? items.Count == count : page.Size < pageSize)
            {
                return items.ToArray();
            }
        }
    }

    internal async Task<(byte[] Bytes, string Extension)?> GetPoster(ServerConnection server, string? path, CancellationToken cancellationToken)
    {
        if (path is null || !PosterPath().IsMatch(path))
        {
            return null;
        }

        await using var selection = new MemoryStream();
        using var request = CreateRequest(HttpMethod.Get, new Uri(server.Origin, path), server.Token);
        using var client = clients.CreateClient(ClientName);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            var extension = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() switch
            {
                "image/jpeg" => ".jpg",
                "image/png" => ".png",
                "image/webp" => ".webp",
                _ => null
            };
            if (!response.IsSuccessStatusCode || extension is null
                || response.Content.Headers.ContentLength > 8 * 1024 * 1024)
            {
                return null;
            }

            await using var body = await response.Content.ReadAsStreamAsync(deadline.Token);
            var buffer = new byte[32 * 1024];
            int read;
            while ((read = await body.ReadAsync(buffer, deadline.Token)) > 0)
            {
                if (selection.Length + read > 8 * 1024 * 1024)
                {
                    return null;
                }

                selection.Write(buffer, 0, read);
            }

            return selection.Length == 0 ? null : (selection.ToArray(), extension);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    internal HttpRequestMessage CreatePartRequest(ServerConnection server, string partPath, HttpMethod method)
    {
        if (!IsPartPath(partPath))
        {
            throw new InvalidDataException("Ungültiger Plex-Dateipfad.");
        }

        return CreateRequest(method, new Uri(server.Origin, partPath), server.Token);
    }

    internal static bool IsId(string? value) => value is not null && IdPattern().IsMatch(value);

    internal static bool IsPartPath(string value) =>
        PartPath().IsMatch(value) && Uri.TryCreate(new Uri("https://example.invalid"), value, out var uri)
            && uri.AbsolutePath.StartsWith("/library/parts/", StringComparison.Ordinal);

    internal static bool TryGetOrigin(PlexConnection connection, bool owned, out Uri origin)
    {
        origin = null!;
        if (connection.Relay || !Uri.TryCreate(connection.Uri, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length != 0
            || uri.AbsolutePath != "/" || uri.Query.Length != 0 || uri.Fragment.Length != 0
            || !uri.IdnHost.EndsWith(".plex.direct", StringComparison.OrdinalIgnoreCase)
            || !IPAddress.TryParse(connection.Address, out var address))
        {
            return false;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        var bytes = address.GetAddressBytes();
        var local = bytes.Length == 4
            ? bytes[0] == 10 || bytes[0] == 172 && bytes[1] is >= 16 and <= 31 || bytes[0] == 192 && bytes[1] == 168
            : (bytes[0] & 0xfe) == 0xfc;
        if (IPAddress.IsLoopback(address) || address.IsIPv6LinkLocal || address.IsIPv6Multicast
            || bytes.Length == 4 && (bytes[0] is 0 or 127 or >= 224 || bytes[0] == 169 && bytes[1] == 254)
            || address.Equals(IPAddress.IPv6Any) || local && !(owned && connection.Local))
        {
            return false;
        }

        var hostLabels = uri.IdnHost.Split('.');
        if (hostLabels.Length != 4
            || !string.Equals(hostLabels[0], AddressLabel(address), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        origin = uri;
        return true;
    }

    internal static string AddressLabel(IPAddress ip) => ip.ToString().Replace('.', '-').Replace(':', '-');

    private async Task<PlexContainer> GetContainer(ServerConnection server, string path, CancellationToken cancellationToken) =>
        (await Read<PlexEnvelope>(HttpMethod.Get, new Uri(server.Origin, path), server.Token, cancellationToken)).MediaContainer;

    private async Task<T> Read<T>(HttpMethod method, Uri uri, string? token, CancellationToken cancellationToken)
    {
        using var client = clients.CreateClient(ClientName);
        using var request = CreateRequest(method, uri, token);
        request.Headers.Accept.ParseAdd("application/json");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));

        try
        {
            using var response = await client.SendAsync(request, deadline.Token);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<T>(JsonOptions, deadline.Token)
                ?? throw new JsonException("Leere Plex-Antwort.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Plex hat nicht rechtzeitig geantwortet.");
        }
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, Uri uri, string? token)
    {
        var request = new HttpRequestMessage(method, uri);
        request.Headers.Add("X-Plex-Client-Identifier", storage.ClientId);
        request.Headers.Add("X-Plex-Product", Product);
        if (!string.IsNullOrEmpty(token))
        {
            request.Headers.Add("X-Plex-Token", token);
        }

        return request;
    }

    [GeneratedRegex(@"\A[A-Za-z0-9_-]{1,128}\z", RegexOptions.CultureInvariant)]
    private static partial Regex IdPattern();

    [GeneratedRegex(@"\A/library/parts/[0-9]+/(?:[0-9]+/)?[A-Za-z0-9_.%+~-]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex PartPath();

    [GeneratedRegex(@"\A/library/metadata/[0-9]+/thumb(?:/[0-9]+)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex PosterPath();
}

internal sealed record PlexPin(int Id, string Code, DateTimeOffset ExpiresAt, string? AuthToken);
internal sealed record PlexAccount(string Username);
internal sealed record PlexResource(string ClientIdentifier, string Name, string Provides, bool Owned, string AccessToken, PlexConnection[] Connections);
internal sealed record PlexConnection(string Uri, string Address, bool Local, bool Relay);
internal sealed record ServerConnection(Uri Origin, string Token);
internal sealed record PlexSection(string Key, string Title, string Type);
internal sealed record PlexEnvelope([property: JsonRequired] PlexContainer MediaContainer);
internal sealed record PlexContainer
{
    public int? Size { get; init; }
    public int? TotalSize { get; init; }
    public int? Offset { get; init; }
    public int? LibrarySectionId { get; init; }
    public string? MachineIdentifier { get; init; }
    public PlexSection[] Directory { get; init; } = [];
    public PlexItem[] Metadata { get; init; } = [];
}

internal sealed record PlexItem(
    string RatingKey,
    string Title,
    int? Year,
    string? Summary,
    string? Thumb,
    string? ContentRating,
    string? OriginallyAvailableAt,
    string? ParentRatingKey,
    string? GrandparentRatingKey,
    int? ParentIndex,
    int? Index,
    PlexMedia[]? Media)
{
    public int? LibrarySectionId { get; init; }
}

internal sealed record PlexMedia(PlexPart[]? Part);
internal sealed record PlexPart(string? Key);
