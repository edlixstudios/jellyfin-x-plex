using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MediaBrowser.Common.Configuration;
using Microsoft.AspNetCore.DataProtection;

namespace Jellyfin.Plugin.PlexBridge;

internal sealed class BridgeStorage
{
    private readonly string _root;
    private readonly IDataProtector _protector;

    public BridgeStorage(IApplicationPaths applicationPaths)
    {
        _root = Path.Combine(applicationPaths.PluginConfigurationsPath, "plex-bridge");
        CreatePrivateDirectory(_root);
        LibraryRoot = Path.Combine(_root, "libraries");
        Directory.CreateDirectory(LibraryRoot);
        var keys = Path.Combine(_root, "keys");
        CreatePrivateDirectory(keys);
        _protector = DataProtectionProvider.Create(new DirectoryInfo(keys), options =>
            options.SetApplicationName("Jellyfin.Plugin.PlexBridge")).CreateProtector("PlexAccount.v1");
        ClientId = Read<string>("client-id.json") ?? Guid.NewGuid().ToString("N");
        Write("client-id.json", ClientId);
    }

    internal string ClientId { get; }
    internal string LibraryRoot { get; }

    internal int ReadProxyPort() => Read<int>("port.json");

    internal void WriteProxyPort(int port) => Write("port.json", port);

    internal AccountSecret? ReadAccount()
    {
        var encrypted = Read<string>("account.json");
        return encrypted is null ? null : JsonSerializer.Deserialize<AccountSecret>(_protector.Unprotect(encrypted));
    }

    internal void WriteAccount(AccountSecret account) =>
        Write("account.json", _protector.Protect(JsonSerializer.Serialize(account)));

    internal void ClearAccount() => File.Delete(Path.Combine(_root, "account.json"));

    internal SectionChoice[] ReadSelection() => Read<SectionChoice[]>("selection.json") ?? [];

    internal void WriteSelection(SectionChoice[] selection) => Write("selection.json", selection);

    internal string GetLibraryPath(SectionChoice section) =>
        Path.Combine(LibraryRoot, StableId(section.ServerId, section.SectionId));

    internal bool OwnsPath(string? candidate)
    {
        if (candidate is null || !Path.IsPathFullyQualified(candidate))
        {
            return false;
        }

        var relative = Path.GetRelativePath(LibraryRoot, candidate);
        return !Path.IsPathRooted(relative) && relative != ".."
            && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    internal CatalogEntry[] ReadCatalog(SectionChoice choice) =>
        Read<CatalogEntry[]>(Path.Combine("catalog", StableId(choice.ServerId, choice.SectionId) + ".json")) ?? [];

    internal void WriteCatalog(SectionChoice choice, CatalogEntry[] entries) =>
        Write(Path.Combine("catalog", StableId(choice.ServerId, choice.SectionId) + ".json"), entries);

    internal void DeleteCatalog(SectionChoice choice) =>
        File.Delete(Path.Combine(_root, "catalog", StableId(choice.ServerId, choice.SectionId) + ".json"));

    internal SectionChoice[] ReadManagedSections() => Read<SectionChoice[]>("managed.json") ?? [];

    internal void WriteManagedSections(SectionChoice[] sections) => Write("managed.json", sections);

    internal static string StableId(params string[] values) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('/', values))));

    internal static bool WriteAtomic(string path, ReadOnlySpan<byte> content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(content))
        {
            return false;
        }

        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(content);
            }

            File.Move(temp, path, overwrite: true);
            return true;
        }
        finally
        {
            File.Delete(temp);
        }
    }

    private static void CreatePrivateDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);
        }
        else
        {
            Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private T? Read<T>(string relativePath)
    {
        var path = Path.Combine(_root, relativePath);
        return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllBytes(path)) : default;
    }

    private void Write<T>(string relativePath, T value) =>
        WriteAtomic(Path.Combine(_root, relativePath), JsonSerializer.SerializeToUtf8Bytes(value));
}

internal sealed record AccountSecret(string Username, string Token);
internal sealed record SectionChoice(string ServerId, string SectionId, string Title, string Type);
internal sealed record CatalogEntry(string Id, string PartPath, string? RatingKey = null);
