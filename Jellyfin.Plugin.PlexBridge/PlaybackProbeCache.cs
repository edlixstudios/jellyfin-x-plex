using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Drawing;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PlexBridge;

internal sealed class PlaybackProbeCache(
    [FromKeyedServices(typeof(PlaybackProbeCache))] IMediaEncoder inner,
    IServiceProvider services,
    IHostApplicationLifetime lifetime,
    ILogger<PlaybackProbeCache> logger) : IMediaEncoder, IDisposable
{
    private static readonly JsonSerializerOptions ProbeJson = new() { NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals };
    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = 16 * 1024 * 1024 });
    private readonly object _prepareLock = new();
    private Preparation? _preparation;

    internal void Prepare(Movie movie)
    {
        if (movie is not { IsShortcut: true, ShortcutPath: { } path, VideoType: VideoType.VideoFile }
            || lifetime.ApplicationStopping.IsCancellationRequested)
        {
            return;
        }

        var proxy = services.GetRequiredService<PlaybackProxy>();
        if (proxy.GetPlaybackEntry(path) is not { } entry)
        {
            return;
        }

        var key = new ProbeKey(path, true, movie.VideoType, movie.IsoType);
        lock (_prepareLock)
        {
            if (_preparation is { Work.IsCompleted: false } || FindCached(key, entry) is not null)
            {
                return;
            }

            // Keep at most one speculative probe active across all movie detail pages.
            _preparation = new Preparation(key, entry, Task.Run(() => PrepareCore(key, entry, proxy)));
        }
    }

    private async Task PrepareCore(ProbeKey key, StreamEntry entry, PlaybackProxy proxy)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            var request = new MediaInfoRequest
            {
                MediaType = DlnaProfileType.Video,
                ExtractChapters = key.ExtractChapters,
                MediaSource = new MediaSourceInfo
                {
                    Path = key.Path,
                    Protocol = MediaProtocol.Http,
                    VideoType = key.VideoType,
                    IsoType = key.IsoType
                }
            };
            await Probe(request, key, entry, proxy, deadline.Token);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            logger.LogDebug("Die Medienprüfung vor dem Filmstart konnte nicht abgeschlossen werden ({ErrorType}).",
                exception.GetType().Name);
        }
    }

    public async Task<MediaInfo> GetMediaInfo(MediaInfoRequest request, CancellationToken cancellationToken)
    {
        var source = request.MediaSource;
        if (request.MediaType != DlnaProfileType.Video
            || source is not { Protocol: MediaProtocol.Http, Path: { } path }
            || source.AnalyzeDurationMs > 0 || source.RequiredHttpHeaders.Count != 0)
        {
            return await inner.GetMediaInfo(request, cancellationToken);
        }

        var proxy = services.GetRequiredService<PlaybackProxy>();
        if (proxy.GetPlaybackEntry(path) is not { } entry)
        {
            return await inner.GetMediaInfo(request, cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var key = new ProbeKey(path, request.ExtractChapters, source.VideoType, source.IsoType);
        Task? preparation;
        lock (_prepareLock)
        {
            preparation = _preparation is { } pending && pending.Key == key && pending.Entry == entry
                ? pending.Work : null;
        }

        if (preparation is not null)
        {
            await preparation.WaitAsync(cancellationToken);
            entry = proxy.GetPlaybackEntry(path);
        }

        if (entry is not null && FindCached(key, entry) is { } cached)
        {
            return JsonSerializer.Deserialize<MediaInfo>(cached.Metadata, ProbeJson)!;
        }

        return await Probe(request, key, entry, proxy, cancellationToken);
    }

    private ProbeResult? FindCached(ProbeKey key, StreamEntry entry) =>
        _cache.TryGetValue<ProbeResult>(key, out var saved) && saved?.Entry == entry ? saved : null;

    private async Task<MediaInfo> Probe(MediaInfoRequest request, ProbeKey key, StreamEntry? entry,
        PlaybackProxy proxy, CancellationToken cancellationToken)
    {
        var info = await inner.GetMediaInfo(request, cancellationToken);
        if (entry is not null && info.VideoStream is { Codec.Length: > 0 } && proxy.GetPlaybackEntry(key.Path) == entry)
        {
            // Jellyfin mutates probe results during its metadata refresh.
            var metadata = JsonSerializer.SerializeToUtf8Bytes(info, ProbeJson);
            _cache.Set(key, new ProbeResult(entry, metadata), new MemoryCacheEntryOptions
            {
                Size = metadata.Length,
                AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(6)
            });
        }

        return info;
    }

    private readonly record struct ProbeKey(string Path, bool ExtractChapters, VideoType? VideoType, IsoType? IsoType);
    private sealed record Preparation(ProbeKey Key, StreamEntry Entry, Task Work);
    private sealed record ProbeResult(StreamEntry Entry, byte[] Metadata);

    public void Dispose() => _cache.Dispose();

    public string EncoderPath => inner.EncoderPath;
    public string ProbePath => inner.ProbePath;
    public Version EncoderVersion => inner.EncoderVersion;
    public bool IsPkeyPauseSupported => inner.IsPkeyPauseSupported;
    public bool IsVaapiDeviceAmd => inner.IsVaapiDeviceAmd;
    public bool IsVaapiDeviceInteliHD => inner.IsVaapiDeviceInteliHD;
    public bool IsVaapiDeviceInteli965 => inner.IsVaapiDeviceInteli965;
    public bool IsVaapiDeviceSupportVulkanDrmModifier => inner.IsVaapiDeviceSupportVulkanDrmModifier;
    public bool IsVaapiDeviceSupportVulkanDrmInterop => inner.IsVaapiDeviceSupportVulkanDrmInterop;
    public bool IsVideoToolboxAv1DecodeAvailable => inner.IsVideoToolboxAv1DecodeAvailable;
    public bool SupportsEncoder(string encoder) => inner.SupportsEncoder(encoder);
    public bool SupportsDecoder(string decoder) => inner.SupportsDecoder(decoder);
    public bool SupportsHwaccel(string hwaccel) => inner.SupportsHwaccel(hwaccel);
    public bool SupportsFilter(string filter) => inner.SupportsFilter(filter);
    public bool SupportsFilterWithOption(FilterOptionType option) => inner.SupportsFilterWithOption(option);
    public bool SupportsBitStreamFilterWithOption(BitStreamFilterOptionType option) => inner.SupportsBitStreamFilterWithOption(option);
    public bool CanEncodeToAudioCodec(string codec) => inner.CanEncodeToAudioCodec(codec);
    public bool CanEncodeToSubtitleCodec(string codec) => inner.CanEncodeToSubtitleCodec(codec);
    public bool CanExtractSubtitles(string codec) => inner.CanExtractSubtitles(codec);
    public Task<string> ExtractAudioImage(string path, int? imageStreamIndex, CancellationToken cancellationToken) =>
        inner.ExtractAudioImage(path, imageStreamIndex, cancellationToken);
    public Task<string> ExtractVideoImage(string inputFile, string container, MediaSourceInfo mediaSource,
        MediaStream videoStream, Video3DFormat? threedFormat, TimeSpan? offset, CancellationToken cancellationToken) =>
        inner.ExtractVideoImage(inputFile, container, mediaSource, videoStream, threedFormat, offset, cancellationToken);
    public Task<string> ExtractVideoImage(string inputFile, string container, MediaSourceInfo mediaSource,
        MediaStream imageStream, int? imageStreamIndex, ImageFormat? targetFormat, CancellationToken cancellationToken) =>
        inner.ExtractVideoImage(inputFile, container, mediaSource, imageStream, imageStreamIndex, targetFormat, cancellationToken);
    public Task<string> ExtractVideoImagesOnIntervalAccelerated(string inputFile, string container, MediaSourceInfo mediaSource,
        MediaStream imageStream, int maxWidth, TimeSpan interval, bool allowHwAccel, bool enableHwEncoding, int? threads,
        int? qualityScale, ProcessPriorityClass? priority, bool enableKeyFrameOnlyExtraction, EncodingHelper encodingHelper,
        CancellationToken cancellationToken) => inner.ExtractVideoImagesOnIntervalAccelerated(inputFile, container,
            mediaSource, imageStream, maxWidth, interval, allowHwAccel, enableHwEncoding, threads, qualityScale, priority,
            enableKeyFrameOnlyExtraction, encodingHelper, cancellationToken);
    public string GetInputArgument(string inputFile, MediaSourceInfo mediaSource) => inner.GetInputArgument(inputFile, mediaSource);
    public string GetInputArgument(IReadOnlyList<string> inputFiles, MediaSourceInfo mediaSource) => inner.GetInputArgument(inputFiles, mediaSource);
    public string GetExternalSubtitleInputArgument(string inputFile) => inner.GetExternalSubtitleInputArgument(inputFile);
    public string GetTimeParameter(long ticks) => inner.GetTimeParameter(ticks);
    public Task ConvertImage(string inputPath, string outputPath) => inner.ConvertImage(inputPath, outputPath);
    public string EscapeSubtitleFilterPath(string path) => inner.EscapeSubtitleFilterPath(path);
    public bool SetFFmpegPath() => inner.SetFFmpegPath();
    public IReadOnlyList<string> GetPrimaryPlaylistVobFiles(string path, uint? titleNumber) => inner.GetPrimaryPlaylistVobFiles(path, titleNumber);
    public IReadOnlyList<string> GetPrimaryPlaylistM2tsFiles(string path) => inner.GetPrimaryPlaylistM2tsFiles(path);
    public string GetInputPathArgument(EncodingJobInfo state) => inner.GetInputPathArgument(state);
    public string GetInputPathArgument(string path, MediaSourceInfo mediaSource) => inner.GetInputPathArgument(path, mediaSource);
    public void GenerateConcatConfig(MediaSourceInfo source, string concatFilePath) => inner.GenerateConcatConfig(source, concatFilePath);
}
