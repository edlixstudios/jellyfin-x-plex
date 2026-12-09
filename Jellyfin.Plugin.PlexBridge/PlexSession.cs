using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PlexBridge;

internal sealed class PlexSession
{
    private readonly PlexClient _plex;
    private readonly BridgeStorage _storage;
    private readonly ILogger<PlexSession> _logger;
    private readonly ConcurrentDictionary<string, ServerConnection> _connections = new(StringComparer.Ordinal);
    private LoginAttempt? _login;
    private AccountSecret? _account;

    public PlexSession(PlexClient plex, BridgeStorage storage, ILogger<PlexSession> logger)
    {
        _plex = plex;
        _storage = storage;
        _logger = logger;
        try
        {
            _account = storage.ReadAccount();
        }
        catch (Exception exception) when (exception is CryptographicException or JsonException)
        {
            _logger.LogWarning("Plex-Zugangsdaten konnten nicht gelesen werden. Erneute Anmeldung erforderlich.");
        }
    }

    internal SemaphoreSlim Gate { get; } = new(1, 1);
    internal string? Username => Volatile.Read(ref _account)?.Username;
    internal bool NeedsLogin { get; private set; }

    internal async Task<Uri> StartLogin(Guid adminId, CancellationToken cancellationToken)
    {
        if (Username is not null)
        {
            throw new InvalidOperationException("Trenne zuerst das verbundene Plex-Konto.");
        }

        var pin = await _plex.StartLogin(cancellationToken);
        if (pin.Id <= 0 || !PlexClient.IsId(pin.Code))
        {
            throw new JsonException("Plex hat keinen gültigen Anmelde-Link erstellt.");
        }

        var expires = pin.ExpiresAt > DateTimeOffset.UtcNow
            ? pin.ExpiresAt
            : DateTimeOffset.UtcNow.AddMinutes(5);
        _login = new LoginAttempt(adminId, pin.Id, expires);
        return _plex.GetLoginUrl(pin);
    }

    internal async Task<string> CheckLogin(Guid adminId, CancellationToken cancellationToken)
    {
        if (_login is not { } login || login.AdminId != adminId || login.ExpiresAt <= DateTimeOffset.UtcNow)
        {
            return "expired";
        }

        if (login.NextCheck > DateTimeOffset.UtcNow)
        {
            return "pending";
        }

        login.NextCheck = DateTimeOffset.UtcNow.AddSeconds(1);
        PlexPin result;
        try
        {
            result = await _plex.CheckLogin(login.PinId, cancellationToken);
        }
        catch (HttpRequestException exception) when (exception.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            _login = null;
            return "expired";
        }

        if (string.IsNullOrEmpty(result.AuthToken))
        {
            return "pending";
        }

        var account = await _plex.GetAccount(result.AuthToken, cancellationToken);
        var secret = new AccountSecret(account.Username, result.AuthToken);
        _storage.WriteAccount(secret);
        Volatile.Write(ref _account, secret);
        _login = null;
        NeedsLogin = false;
        return "connected";
    }

    internal async Task<PlexResource[]> Discover(CancellationToken cancellationToken)
    {
        var account = Volatile.Read(ref _account) ?? throw new InvalidOperationException("Verbinde zuerst ein Plex-Konto.");
        try
        {
            return await _plex.Discover(account.Token, cancellationToken);
        }
        catch (HttpRequestException exception) when (exception.StatusCode == HttpStatusCode.Unauthorized)
        {
            NeedsLogin = true;
            _connections.Clear();
            throw;
        }
    }

    internal async Task<ServerConnection> Connect(PlexResource resource, CancellationToken cancellationToken)
    {
        var connection = await _plex.Connect(resource, cancellationToken);
        if (Username is not null)
        {
            _connections[resource.ClientIdentifier] = connection;
        }

        return connection;
    }

    internal async Task<ServerConnection?> GetConnection(string id, CancellationToken cancellationToken)
    {
        var account = Volatile.Read(ref _account);
        if (account is null || NeedsLogin)
        {
            return null;
        }

        if (_connections.TryGetValue(id, out var cached))
        {
            return cached;
        }

        var resource = (await Discover(cancellationToken)).FirstOrDefault(server => server.ClientIdentifier == id);
        if (resource is null || !ReferenceEquals(Volatile.Read(ref _account), account))
        {
            return null;
        }

        var connection = await _plex.Connect(resource, cancellationToken);
        if (!ReferenceEquals(Volatile.Read(ref _account), account))
        {
            return null;
        }

        _connections[id] = connection;
        return connection;
    }

    internal void InvalidateConnection(string id) => _connections.TryRemove(id, out _);

    internal void Disconnect()
    {
        Volatile.Write(ref _account, null);
        _connections.Clear();
        _login = null;
        NeedsLogin = false;
        _storage.ClearAccount();
    }

    private sealed record LoginAttempt(Guid AdminId, int PinId, DateTimeOffset ExpiresAt)
    {
        public DateTimeOffset NextCheck { get; set; }
    }
}
