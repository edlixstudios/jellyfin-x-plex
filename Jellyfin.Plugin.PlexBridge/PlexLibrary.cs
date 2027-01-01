using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PlexBridge;

internal sealed class PlexLibrary
{
    private readonly BridgeStorage _storage;
    private readonly PlexSession _session;
    private readonly PlexClient _plex;
    private readonly ILibraryManager _library;
    private readonly ITaskManager _tasks;
    private readonly IProviderManager _providers;
    private readonly IDirectoryService _directories;
    private readonly ILogger<PlexLibrary> _logger;
    private ConcurrentDictionary<string, StreamEntry> _streams;

    public PlexLibrary(BridgeStorage storage, PlexSession session, PlexClient plex, ILibraryManager library,
        ITaskManager tasks, IProviderManager providers, IDirectoryService directories, ILogger<PlexLibrary> logger)
    {
        _storage = storage;
        _session = session;
        _plex = plex;
        _library = library;
        _tasks = tasks;
        _providers = providers;
        _directories = directories;
        _logger = logger;
        _streams = LoadStreams();
    }

    internal SyncSummary? LastSync { get; private set; }

    internal bool TryGetStream(string id, out StreamEntry? entry) =>
        Volatile.Read(ref _streams).TryGetValue(id, out entry);

    internal async Task<StreamEntry?> RefreshStreamPart(StreamEntry stale, ServerConnection server, CancellationToken cancellationToken)
    {
        await _session.Gate.WaitAsync(cancellationToken);
        try
        {
            if (!TryGetStream(stale.Id, out var current) || current is null || !SameSection(current.Section, stale.Section)
                || !_storage.ReadSelection().Any(section => SameSection(section, current.Section))
                || await _session.GetConnection(current.ServerId, cancellationToken) != server)
            {
                return null;
            }

            if (current.PartPath != stale.PartPath)
            {
                return current;
            }

            var ratingKey = current.RatingKey ?? FindLegacyRatingKey(current, cancellationToken);
            if (ratingKey is null || !MatchesRatingKey(current, ratingKey))
            {
                return null;
            }

            var part = await _plex.GetCurrentPart(server, current.Section.SectionId, ratingKey, cancellationToken);
            if (part is null || part == current.PartPath)
            {
                return null;
            }

            var catalog = _storage.ReadCatalog(current.Section);
            var index = Array.FindIndex(catalog, item => item.Id == current.Id && item.PartPath == current.PartPath);
            if (index < 0)
            {
                return null;
            }

            catalog[index] = new CatalogEntry(current.Id, part, ratingKey);
            _storage.WriteCatalog(current.Section, catalog);
            var updated = current with { PartPath = part, RatingKey = ratingKey };
            Volatile.Read(ref _streams)[current.Id] = updated;
            return updated;
        }
        catch (Exception exception) when (IsPlexFailure(exception) || exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug("Der Plex-Dateiverweis konnte nicht aktualisiert werden ({ErrorType}).", exception.GetType().Name);
            return null;
        }
        finally
        {
            _session.Gate.Release();
        }
    }

    private string? FindLegacyRatingKey(StreamEntry entry, CancellationToken cancellationToken)
    {
        var root = _storage.GetLibraryPath(entry.Section);
        if (!Directory.Exists(root))
        {
            return null;
        }

        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var file in Directory.EnumerateFiles(root, "*.strm", options))
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Legacy movie names contain the key, and episode names append it after " - ".
            var name = Path.GetFileNameWithoutExtension(file);
            var separator = name.LastIndexOf(" - ", StringComparison.Ordinal);
            var ratingKey = separator < 0 ? name : name[(separator + 3)..];
            if (MatchesRatingKey(entry, ratingKey))
            {
                return ratingKey;
            }
        }

        return null;
    }

    private static bool MatchesRatingKey(StreamEntry entry, string ratingKey) =>
        PlexClient.IsId(ratingKey) && BridgeStorage.StableId(entry.ServerId, entry.Section.SectionId, ratingKey) == entry.Id;

    internal async Task<SourceList> List(CancellationToken cancellationToken)
    {
        var sections = new List<SectionChoice>();
        var unavailable = new List<string>();
        foreach (var resource in await _session.Discover(cancellationToken))
        {
            try
            {
                var server = await _session.Connect(resource, cancellationToken);
                foreach (var section in await _plex.GetSections(server, cancellationToken))
                {
                    sections.Add(new SectionChoice(resource.ClientIdentifier, section.Key,
                        $"{resource.Name} / {section.Title}", section.Type));
                }
            }
            catch (Exception exception) when (IsPlexFailure(exception))
            {
                unavailable.Add(resource.Name);
            }
        }

        return new SourceList(sections.ToArray(), unavailable.ToArray());
    }

    internal async Task<SyncSummary> Sync(int port, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var choices = _storage.ReadSelection();
        var managed = _storage.ReadManagedSections().ToList();
        var errors = new List<string>();

        foreach (var removed in managed.Where(old => !choices.Any(choice => SameSection(choice, old))).ToArray())
        {
            await RemoveSection(removed);
            managed.Remove(removed);
            _storage.WriteManagedSections(managed.ToArray());
        }

        var resources = choices.Length == 0 ? [] : await _session.Discover(cancellationToken);
        var count = 0;
        var completed = 0;
        foreach (var group in choices.GroupBy(section => section.ServerId))
        {
            var resource = Array.Find(resources, server => server.ClientIdentifier == group.Key);
            ServerConnection? server = null;
            if (resource is not null)
            {
                try
                {
                    server = await _session.Connect(resource, cancellationToken);
                }
                catch (Exception exception) when (IsPlexFailure(exception))
                {
                    _logger.LogDebug("Der Plex-Server {ServerId} ist gerade nicht erreichbar.", group.Key);
                }
            }

            if (server is null)
            {
                _session.InvalidateConnection(group.Key);
            }

            foreach (var section in group)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (server is null)
                {
                    errors.Add($"{section.Title}: Plex-Server nicht erreichbar oder Freigabe fehlt.");
                }
                else
                {
                    try
                    {
                        if (!managed.Any(old => SameSection(section, old)))
                        {
                            managed.Add(section);
                            _storage.WriteManagedSections(managed.ToArray());
                        }

                        count += await SyncSection(server, section, port, cancellationToken);
                    }
                    catch (Exception exception) when (IsPlexFailure(exception) || exception is IOException or UnauthorizedAccessException)
                    {
                        errors.Add($"{section.Title}: Import fehlgeschlagen.");
                        _logger.LogWarning("Plex-Bibliothek {Section} konnte nicht aktualisiert werden ({ErrorType}).",
                            section.SectionId, exception.GetType().Name);
                        if (exception is HttpRequestException { StatusCode: HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized })
                        {
                            _session.InvalidateConnection(section.ServerId);
                        }
                    }
                }

                progress?.Report(90d * ++completed / choices.Length);
            }
        }

        RefreshStreams();
        QueueLibraryScan();
        progress?.Report(100);
        return LastSync = new SyncSummary(DateTimeOffset.UtcNow, count, errors.ToArray());
    }

    internal async Task Disconnect(CancellationToken cancellationToken)
    {
        _session.Disconnect();
        _storage.WriteSelection([]);
        RefreshStreams();
        var managed = _storage.ReadManagedSections().ToList();
        foreach (var section in managed.ToArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            await RemoveSection(section);
            managed.Remove(section);
            _storage.WriteManagedSections(managed.ToArray());
        }

        LastSync = null;
        QueueLibraryScan();
    }

    private void QueueLibraryScan()
    {
        var scan = _tasks.ScheduledTasks.First(task => task.ScheduledTask.Key == "RefreshLibrary");
        _tasks.QueueScheduledTask(scan.ScheduledTask, new TaskOptions());
    }

    internal static bool SameSection(SectionChoice first, SectionChoice second) =>
        first.ServerId == second.ServerId && first.SectionId == second.SectionId;

    private async Task<int> SyncSection(ServerConnection server, SectionChoice section, int port, CancellationToken cancellationToken)
    {
        // Read every page before changing the indexed library.
        var items = section.Type == "movie"
            ? new SectionItems(await _plex.GetItems(server, section.SectionId, 1, cancellationToken), [], [], [])
            : new SectionItems([], await _plex.GetItems(server, section.SectionId, 2, cancellationToken),
                await _plex.GetItems(server, section.SectionId, 3, cancellationToken),
                await _plex.GetItems(server, section.SectionId, 4, cancellationToken));
        var root = _storage.GetLibraryPath(section);
        var desired = PlanSection(root, section, items, port);
        // Jellyfin skips pruning when a library root is completely empty.
        desired.Files.Add(Path.Combine(root, "plex-bridge.plex"), []);
        var keepFiles = new HashSet<string>(desired.Files.Keys, StringComparer.Ordinal);
        var changedMetadata = new List<string>();

        foreach (var (file, contents) in desired.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (BridgeStorage.WriteAtomic(file, contents) && Path.GetExtension(file) == ".nfo")
            {
                changedMetadata.Add(file);
            }
        }

        foreach (var (file, poster) in desired.Posters)
        {
            var existing = new[] { file, Path.ChangeExtension(file, ".png"), Path.ChangeExtension(file, ".webp") }
                .FirstOrDefault(File.Exists);
            if (existing is not null)
            {
                keepFiles.Add(existing);
            }

            var marker = file + ".plex";
            keepFiles.Add(marker);
            if (existing is not null && File.Exists(marker) && File.ReadAllText(marker) == poster)
            {
                continue;
            }

            try
            {
                var image = await _plex.GetPoster(server, poster, cancellationToken);
                if (image is { } artwork)
                {
                    var destination = Path.ChangeExtension(file, artwork.Extension);
                    BridgeStorage.WriteAtomic(destination, artwork.Bytes);
                    BridgeStorage.WriteAtomic(marker, Encoding.UTF8.GetBytes(poster));
                    if (existing is not null)
                    {
                        keepFiles.Remove(existing);
                    }

                    keepFiles.Add(destination);
                }
            }
            catch (Exception exception) when (IsPlexFailure(exception))
            {
                _logger.LogDebug("Plex-Poster konnte nicht geladen werden.");
            }
        }

        Directory.CreateDirectory(root);
        _storage.WriteCatalog(section, desired.Entries.ToArray());
        RefreshStreams();
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            if (!keepFiles.Contains(file) && IsGeneratedFile(file))
            {
                File.Delete(file);
            }
        }

        foreach (var directory in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories).OrderByDescending(path => path.Length))
        {
            if (!Directory.EnumerateFileSystemEntries(directory).Any())
            {
                Directory.Delete(directory);
            }
        }

        if (!_library.GetVirtualFolders().Any(folder => folder.Locations.Contains(root, StringComparer.Ordinal)))
        {
            var name = $"Plex · {DisplayName(section.Title)} [{Path.GetFileName(root)[..8]}]";
            await _library.AddVirtualFolder(name, section.Type == "movie" ? CollectionTypeOptions.movies : CollectionTypeOptions.tvshows,
                new LibraryOptions
                {
                    PathInfos = [new MediaPathInfo { Path = root }],
                    TypeOptions = new[] { "Movie", "Series", "Season", "Episode" }.Select(type => new TypeOptions { Type = type }).ToArray(),
                    SaveLocalMetadata = false
                }, false);
        }

        foreach (var file in changedMetadata)
        {
            var isFolder = Path.GetFileName(file) is "tvshow.nfo" or "season.nfo";
            var itemPath = isFolder ? Path.GetDirectoryName(file)! : Path.ChangeExtension(file, ".strm");
            if (_library.FindByPath(itemPath, isFolder) is { } item)
            {
                _providers.QueueRefresh(item.Id, new MetadataRefreshOptions(_directories)
                {
                    MetadataRefreshMode = MetadataRefreshMode.FullRefresh,
                    ReplaceAllMetadata = true
                }, RefreshPriority.Normal);
            }
        }

        return desired.Entries.Count;
    }

    private async Task RemoveSection(SectionChoice section)
    {
        var path = _storage.GetLibraryPath(section);
        foreach (var folder in _library.GetVirtualFolders().Where(folder => folder.Locations is [var location] && location == path))
        {
            await _library.RemoveVirtualFolder(folder.Name, false);
        }

        if (_library.GetVirtualFolders().Any(folder => folder.Locations.Contains(path, StringComparer.Ordinal)))
        {
            throw new InvalidOperationException("Entferne den Plex-Pfad zuerst aus der gemeinsam genutzten Jellyfin-Bibliothek.");
        }

        if (Directory.Exists(path))
        {
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).Where(IsGeneratedFile))
            {
                File.Delete(file);
            }

            foreach (var directory in Directory.EnumerateDirectories(path, "*", SearchOption.AllDirectories).OrderByDescending(value => value.Length).Append(path))
            {
                if (!Directory.EnumerateFileSystemEntries(directory).Any())
                {
                    Directory.Delete(directory);
                }
            }
        }

        _storage.DeleteCatalog(section);
    }

    private void RefreshStreams() => Volatile.Write(ref _streams, LoadStreams());

    private ConcurrentDictionary<string, StreamEntry> LoadStreams() =>
        new(_storage.ReadSelection().SelectMany(choice => _storage.ReadCatalog(choice)
            .Select(entry => KeyValuePair.Create(entry.Id, new StreamEntry(entry.Id, choice, entry.PartPath, entry.RatingKey)))),
            StringComparer.Ordinal);

    internal static SectionFiles PlanSection(string root, SectionChoice section, SectionItems items, int port)
    {
        var files = new SectionFiles();
        foreach (var movie in items.Movies)
        {
            var folder = Path.Combine(root, movie.RatingKey);
            AddVideo(files, section, movie, Path.Combine(folder, movie.RatingKey), "movie", port);
            AddPoster(files, folder, "poster", movie.Thumb);
        }

        var shows = items.Shows.ToDictionary(show => show.RatingKey, StringComparer.Ordinal);
        foreach (var show in items.Shows)
        {
            var folder = Path.Combine(root, show.RatingKey);
            AddNfo(files, Path.Combine(folder, "tvshow.nfo"), "tvshow", show);
            AddPoster(files, folder, "poster", show.Thumb);
        }

        foreach (var season in items.Seasons)
        {
            if (season.ParentRatingKey is { } parent && shows.ContainsKey(parent) && season.Index is >= 0)
            {
                var folder = Path.Combine(root, parent, $"Season {season.Index:00}");
                AddNfo(files, Path.Combine(folder, "season.nfo"), "season", season, new XElement("seasonnumber", season.Index));
                AddPoster(files, folder, "poster", season.Thumb);
            }
        }

        foreach (var episode in items.Episodes)
        {
            if (episode.GrandparentRatingKey is not { } show || !shows.ContainsKey(show)
                || episode.ParentIndex is not >= 0 || episode.Index is not >= 0)
            {
                continue;
            }

            var folder = Path.Combine(root, show, $"Season {episode.ParentIndex:00}");
            var stem = $"S{episode.ParentIndex:00}E{episode.Index:00} - {episode.RatingKey}";
            AddVideo(files, section, episode, Path.Combine(folder, stem), "episodedetails", port,
                new XElement("season", episode.ParentIndex), new XElement("episode", episode.Index));
            AddPoster(files, folder, stem + "-thumb", episode.Thumb);
        }

        return files;
    }

    private static void AddVideo(SectionFiles files, SectionChoice section, PlexItem item, string stem, string nfoType,
        int port, params XElement[] extra)
    {
        var part = PlexClient.SelectPart(item);
        if (part is null)
        {
            return;
        }

        var id = BridgeStorage.StableId(section.ServerId, section.SectionId, item.RatingKey);
        files.Entries.Add(new CatalogEntry(id, part, item.RatingKey));
        files.Files.Add(stem + ".strm", Encoding.UTF8.GetBytes($"http://127.0.0.1:{port}/plex/{id}"));
        AddNfo(files, stem + ".nfo", nfoType, item, extra);
    }

    private static void AddNfo(SectionFiles files, string path, string kind, PlexItem item, params XElement[] extra)
    {
        var element = new XElement(kind, new XElement("title", CleanXml(item.Title)), new XElement("plot", CleanXml(item.Summary)),
            new XElement("uniqueid", new XAttribute("type", "plex"), item.RatingKey),
            item.Year is not null ? new XElement("year", item.Year) : null,
            item.OriginallyAvailableAt is not null ? new XElement("premiered", CleanXml(item.OriginallyAvailableAt)) : null,
            item.ContentRating is not null ? new XElement("mpaa", CleanXml(item.ContentRating)) : null,
            extra);
        files.Files[path] = Encoding.UTF8.GetBytes(element.ToString());
    }

    private static string CleanXml(string? value) =>
        value is null ? string.Empty : string.Concat(value.EnumerateRunes().Where(rune =>
            rune.IsBmp ? XmlConvert.IsXmlChar((char)rune.Value) : rune.Value <= 0x10ffff));

    private static void AddPoster(SectionFiles files, string folder, string name, string? thumb)
    {
        if (!string.IsNullOrEmpty(thumb))
        {
            files.Posters[Path.Combine(folder, name + ".jpg")] = thumb;
        }
    }

    private static bool IsGeneratedFile(string path) =>
        Path.GetExtension(path) is ".strm" or ".nfo" or ".jpg" or ".plex"
        || (Path.GetExtension(path) is ".png" or ".webp"
            && (Path.GetFileNameWithoutExtension(path) == "poster"
                || Path.GetFileNameWithoutExtension(path).EndsWith("-thumb", StringComparison.Ordinal)));

    private static string DisplayName(string value) =>
        string.Concat(value.Replace(" / ", " · ", StringComparison.Ordinal)
            .Where(character => !"<>:\"/\\|?*".Contains(character) && !char.IsControl(character)).Take(112)).Trim(' ', '.');

    private static bool IsPlexFailure(Exception exception) =>
        exception is HttpRequestException or JsonException or TimeoutException;
}

internal sealed record SectionItems(PlexItem[] Movies, PlexItem[] Shows, PlexItem[] Seasons, PlexItem[] Episodes);
internal sealed record StreamEntry(string Id, SectionChoice Section, string PartPath, string? RatingKey)
{
    internal string ServerId => Section.ServerId;
}
internal sealed class SectionFiles
{
    internal Dictionary<string, byte[]> Files { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, string> Posters { get; } = new(StringComparer.Ordinal);
    internal List<CatalogEntry> Entries { get; } = [];
}
internal sealed record SourceList(SectionChoice[] Sections, string[] Unavailable);
internal sealed record SyncSummary(DateTimeOffset FinishedAt, int Titles, string[] Errors);
