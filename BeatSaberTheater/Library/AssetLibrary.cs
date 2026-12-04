using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security;
using System.Text.RegularExpressions;
using System.Threading;
using BeatSaberTheater.Util;
using BeatSaberTheater.Video.Config;
using Newtonsoft.Json;
using Format = BeatSaberTheater.Settings.VideoFormats.Format;

namespace BeatSaberTheater.Library;

internal enum AssetFolderState { Absent, Empty, Verified, Unverifiable }
internal enum PublishResult { Published, AlreadyPresent, Failed, Refused }

internal sealed class AssetMetadata
{
    public AssetMetadata(string? title, string? author, int duration)
    {
        Title = title;
        Author = author;
        Duration = duration;
    }

    public string? Title { get; }
    public string? Author { get; }
    public int Duration { get; }
}

internal enum DeleteOutcome { Deleted, Gone, Partial, Refused }

internal sealed class LibraryAsset
{
    public LibraryAsset(string key, VideoSource source, string? title, string? author, int? duration,
        List<(Format Format, long Size, DateTime LastWriteUtc)> media)
    {
        Key = key;
        Source = source;
        Title = title;
        Author = author;
        Duration = duration;
        Media = Array.AsReadOnly(media.ToArray());
        TotalSize = media.Sum(file => file.Size);
        NewestUtc = media.Count == 0 ? default : media.Max(file => file.LastWriteUtc);
    }

    public string Key { get; }
    public VideoSource Source { get; }
    public string? Title { get; }
    public string? Author { get; }
    public int? Duration { get; }
    public IReadOnlyList<(Format Format, long Size, DateTime LastWriteUtc)> Media { get; }
    public long TotalSize { get; }
    public DateTime NewestUtc { get; }
}

internal sealed class AssetLibrary
{
    private readonly LoggingService _log;
    // Process-wide, so a snapshot taken in a new App container after a menu restart still sees an older worker's changes.
    private static int _usageRevision;

    internal int UsageRevision => Volatile.Read(ref _usageRevision);
    internal void BumpUsageRevision() => Interlocked.Increment(ref _usageRevision);
    internal const string BlockedMessage = "Video library folder can't be verified (see log)";
    private const string ManifestName = "asset.json";
    private static readonly string[] MediaNames = { "video.mp4", "video.vp9.mp4", "video.webm" };
    private static readonly Format[] ManagedFormats = { Format.Mp4, Format.Vp9, Format.Webm };
    private enum InspectionState { Missing, Unreadable, Mismatch, Verified }
    private readonly record struct AssetInspection(InspectionState State, LibraryAsset? Asset = null,
        string? Detail = null);
    private readonly ConcurrentDictionary<string, CacheEntry> _cache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, object> _keyLocks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _logged = new(StringComparer.Ordinal);

    private sealed class AssetManifest
    {
        [JsonProperty("source")] public ManifestSource? Source { get; set; }
        [JsonProperty("title")] public string? Title { get; set; }
        [JsonProperty("author")] public string? Author { get; set; }
        [JsonProperty("duration")] public int Duration { get; set; }
    }

    private sealed class ManifestSource
    {
        [JsonProperty("kind")] public string? Kind { get; set; }
        [JsonProperty("id", NullValueHandling = NullValueHandling.Ignore)] public string? Id { get; set; }
        [JsonProperty("url", NullValueHandling = NullValueHandling.Ignore)] public string? Url { get; set; }

        [JsonIgnore]
        public bool IsValid => Kind switch
        {
            "youtube" => Id != null && YouTubeKey.IsValidId(Id) && Url == null,
            "url" => !string.IsNullOrEmpty(Url) && Id == null,
            _ => false
        };

        public bool Matches(VideoSource source) => source.Kind == VideoSourceKind.YouTube
            ? Kind == "youtube" && Id == source.YouTubeId
            : Kind == "url" && Url == source.DownloadUrl;
    }

    private sealed class CacheEntry
    {
        public FolderContents? Contents;
    }

    private sealed class FolderContents
    {
        public bool Exists;
        public int MediaMask;
        public bool HasMedia => MediaMask != 0;
        public bool Unreadable;
        public ManifestSource? Source;
    }

    public AssetLibrary(LoggingService log)
    {
        _log = log;
    }

    public object KeyLock(string key) => _keyLocks.GetOrAdd(key, _ => new object());

    public AssetFolderState GetState(VideoSource source) => GetState(source, out _);

    private AssetFolderState GetState(VideoSource source, out int mediaMask)
    {
        mediaMask = 0;
        if (source.AssetKey is not { } key) return AssetFolderState.Absent;
        // Cache the observed identity, so even colliding URL keys are checked against the actual source.
        // Invalidation removes the whole entry. A concurrent first read can only populate the old entry.
        var entry = _cache.GetOrAdd(key, _ => new CacheEntry());
        var contents = Volatile.Read(ref entry.Contents);
        if (contents == null)
        {
            var observed = ReadFolder(key);
            contents = Interlocked.CompareExchange(ref entry.Contents, observed, null) ?? observed;
        }

        mediaMask = contents.MediaMask;
        return Classify(source, key, contents);
    }

    public bool TryGetPresent(VideoSource source, Format format, out string path) =>
        TryGetPresent(source, format, out path, out _);

    internal bool TryGetPresent(VideoSource source, Format format, out string path, out bool otherFormat)
    {
        path = "";
        otherFormat = false;
        if (source.AssetKey is not { } key || GetState(source, out var mediaMask) != AssetFolderState.Verified)
            return false;
        var candidate = LibraryPaths.AssetMediaPath(key, format);
        if (File.Exists(candidate))
        {
            path = candidate;
            return true;
        }

        // The folder read already collected the formats. Reuse it to keep the Search badge within its I/O budget.
        otherFormat = (mediaMask & ~(1 << (int)format)) != 0;
        return false;
    }

    internal bool TryInspectImportDeleteCopy(VideoSource source, Format format, out string path)
    {
        path = "";
        if (source.AssetKey is not { } key) return false;

        lock (KeyLock(key))
        {
            // Playback can recover YouTube identity from a key. Removing the original requires the actual manifest.
            var folder = LibraryPaths.AssetDir(key);
            if (!ManagedEntryExists(folder, directory: true)) return false;
            var manifest = Path.Combine(folder, ManifestName);
            if (!ManagedEntryExists(manifest) || ReadManifest(manifest)?.Matches(source) != true) return false;

            var candidate = LibraryPaths.AssetMediaPath(key, format);
            if (!ManagedEntryExists(candidate) || new FileInfo(candidate).Length == 0) return false;
            path = candidate;
            return true;
        }
    }

    public PublishResult Publish(VideoSource source, Format format, string stagedFile, AssetMetadata meta)
    {
        if (!File.Exists(stagedFile) || new FileInfo(stagedFile).Length == 0) return PublishResult.Failed;
        var key = source.AssetKey!;
        lock (KeyLock(key))
        {
            // Publish rechecks on disk in case a user modified the folder since the first resolution.
            var contents = ReadFolder(key);
            var state = Classify(source, key, contents);
            if (state == AssetFolderState.Unverifiable)
            {
                _cache.TryRemove(key, out _);
                return PublishResult.Refused;
            }

            var finalPath = LibraryPaths.AssetMediaPath(key, format);
            if (File.Exists(finalPath))
            {
                _cache.TryRemove(key, out _);
                return PublishResult.AlreadyPresent;
            }

            var manifestPath = Path.Combine(LibraryPaths.AssetDir(key), ManifestName);
            try
            {
                if (state != AssetFolderState.Verified || contents.Source == null)
                {
                    var identity = source.Kind == VideoSourceKind.YouTube
                        ? new ManifestSource { Kind = "youtube", Id = source.YouTubeId }
                        : new ManifestSource { Kind = "url", Url = source.DownloadUrl };
                    var manifest = new AssetManifest
                    {
                        Source = identity, Title = meta.Title, Author = meta.Author, Duration = meta.Duration
                    };
                    AtomicFile.WriteAllText(manifestPath, JsonConvert.SerializeObject(manifest, Formatting.Indented));
                }

                if (ReadManifest(manifestPath)?.Matches(source) != true)
                    throw new IOException("Could not verify the video library manifest before publish.");
                File.Move(stagedFile, finalPath);
            }
            finally
            {
                _cache.TryRemove(key, out _);
            }

            _log.Info($"Published {key} ({format})");
            return PublishResult.Published;
        }
    }

    internal static bool IsAssetKey(string name) =>
        YouTubeKey.TryDecode(name, out _) || Regex.IsMatch(name, @"\Aurl-[0-9a-f]{32}\z", RegexOptions.CultureInvariant);

    internal static string? KeyFromMediaPath(string? path)
    {
        if (path == null || !LibraryPaths.IsUnder(LibraryPaths.LibraryRoot, path)) return null;
        var key = Path.GetFileName(Path.GetDirectoryName(Path.GetFullPath(path)))?.ToLowerInvariant();
        return key != null && IsAssetKey(key) ? key : null;
    }

    internal IReadOnlyList<LibraryAsset> ListAssets(CancellationToken token, out int unreadable)
    {
        unreadable = 0;
        var assets = new List<LibraryAsset>();
        try
        {
            foreach (var folder in Directory.EnumerateDirectories(LibraryPaths.LibraryRoot))
            {
                token.ThrowIfCancellationRequested();
                var key = Path.GetFileName(folder);
                if (!IsAssetKey(key)) continue;

                var inspection = Inspect(key);
                if (inspection is { State: InspectionState.Verified, Asset: { Media.Count: > 0 } asset })
                {
                    assets.Add(asset);
                }
                else if (inspection.State is InspectionState.Unreadable or InspectionState.Mismatch)
                {
                    unreadable++;
                    _log.Warn($"Library folder {key}: {inspection.State}. {inspection.Detail}");
                }
            }
        }
        catch (DirectoryNotFoundException) { }
        catch (FileNotFoundException) { }

        token.ThrowIfCancellationRequested();
        return assets;
    }

    private AssetInspection Inspect(string key)
    {
        var folder = LibraryPaths.AssetDir(key);
        try
        {
            // The library root may be mounted through a junction, but the managed entries may not be links.
            if (!ManagedEntryExists(folder, directory: true)) return new AssetInspection(InspectionState.Missing);
            var media = new List<(Format, long, DateTime)>();
            foreach (var format in ManagedFormats)
            {
                var path = LibraryPaths.AssetMediaPath(key, format);
                if (!ManagedEntryExists(path)) continue;
                var file = new FileInfo(path);
                media.Add((format, file.Length, file.LastWriteTimeUtc));
            }

            var manifestPath = Path.Combine(folder, ManifestName);
            AssetManifest? manifest = null;
            VideoSource source;
            if (ManagedEntryExists(manifestPath))
            {
                try
                {
                    manifest = JsonConvert.DeserializeObject<AssetManifest>(File.ReadAllText(manifestPath));
                }
                catch (JsonException e)
                {
                    return new AssetInspection(InspectionState.Mismatch, Detail: e.Message);
                }

                if (manifest?.Source is not { IsValid: true } identity)
                    return new AssetInspection(InspectionState.Mismatch, Detail: "Invalid asset.json source.");
                source = VideoSource.Parse(new VideoConfig { videoID = identity.Id, videoUrl = identity.Url },
                    null, LocalBase.Binding);
                if (source.AssetKey != key || !identity.Matches(source))
                    return new AssetInspection(InspectionState.Mismatch, Detail: "asset.json source differs from the key.");
            }
            else if (YouTubeKey.TryDecode(key, out var id))
            {
                source = VideoSource.Parse(new VideoConfig { videoID = id }, null, LocalBase.Binding);
            }
            else
            {
                return new AssetInspection(InspectionState.Mismatch, Detail: "URL asset has no asset.json.");
            }

            return new AssetInspection(InspectionState.Verified,
                new LibraryAsset(key, source, manifest?.Title, manifest?.Author, manifest?.Duration, media));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SecurityException)
        {
            return new AssetInspection(InspectionState.Unreadable, Detail: e.Message);
        }
    }

    private static bool ManagedEntryExists(string path, bool directory = false)
    {
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }

        if ((attributes & FileAttributes.ReparsePoint) != 0 ||
            ((attributes & FileAttributes.Directory) != 0) != directory)
            throw new IOException($"Unexpected file type or link: {path}");
        return true;
    }

    internal DeleteOutcome DeleteAsset(string key, out string? error)
    {
        error = null;
        if (!IsAssetKey(key))
        {
            error = BlockedMessage;
            return DeleteOutcome.Refused;
        }

        lock (KeyLock(key))
        {
            try
            {
                var inspection = Inspect(key);
                if (inspection.State == InspectionState.Missing) return DeleteOutcome.Gone;
                if (inspection.Asset is not { } asset)
                {
                    error = BlockedMessage;
                    return DeleteOutcome.Refused;
                }

                var folder = LibraryPaths.AssetDir(key);
                var failures = new List<string>();
                foreach (var file in asset.Media)
                {
                    var path = LibraryPaths.AssetMediaPath(key, file.Format);
                    try
                    {
                        if (ManagedEntryExists(folder, directory: true) && ManagedEntryExists(path))
                            File.Delete(path);
                    }
                    catch (Exception e)
                    {
                        failures.Add($"{Path.GetFileName(path)}: {e.Message}");
                    }
                }

                try
                {
                    if (ManagedEntryExists(folder, directory: true))
                    {
                        // A survivor must keep its manifest so playback and a later delete can still verify it.
                        var remaining = ManagedFormats.Select(format => LibraryPaths.AssetMediaPath(key, format))
                            .Where(path => ManagedEntryExists(path)).Select(Path.GetFileName).ToArray();
                        if (remaining.Length > 0)
                        {
                            failures.Add($"Remaining files: {string.Join(", ", remaining)}");
                        }
                        else
                        {
                            var manifest = Path.Combine(folder, ManifestName);
                            if (ManagedEntryExists(manifest)) File.Delete(manifest);
                            if (!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
                            else _log.Info($"Kept library folder {key} because it contains other files.");
                        }
                    }
                }
                catch (Exception e)
                {
                    failures.Add(e.Message);
                }

                if (failures.Count == 0) return DeleteOutcome.Deleted;
                error = string.Join(" | ", failures);
                return DeleteOutcome.Partial;
            }
            finally
            {
                _cache.TryRemove(key, out _);
            }
        }
    }

    private AssetFolderState Classify(VideoSource source, string key, FolderContents contents)
    {
        if (!contents.Exists) return AssetFolderState.Absent;
        if (!contents.Unreadable)
        {
            if (contents.Source != null)
            {
                if (contents.Source.Matches(source))
                    return contents.HasMedia ? AssetFolderState.Verified : AssetFolderState.Empty;
                if (!contents.HasMedia) return AssetFolderState.Empty;
            }
            else if (!contents.HasMedia) return AssetFolderState.Empty;
            else if (source.Kind == VideoSourceKind.YouTube &&
                     YouTubeKey.TryDecode(key, out var id) && id == source.YouTubeId)
                return AssetFolderState.Verified;
        }

        if (_logged.TryAdd(key, 0)) _log.Error($"Unverifiable video library folder: {key}");
        return AssetFolderState.Unverifiable;
    }

    private FolderContents ReadFolder(string key)
    {
        var folder = LibraryPaths.AssetDir(key);
        try
        {
            var files = Directory.GetFiles(folder);
            if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0)
                return new FolderContents { Exists = true, Unreadable = true };

            var mediaMask = 0;
            foreach (var path in files)
            {
                if (!MediaNames.Contains(Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)) continue;
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    return new FolderContents { Exists = true, Unreadable = true };
                mediaMask |= 1 << (int)LibraryPaths.FormatOfPath(path)!.Value;
            }

            return new FolderContents
            {
                Exists = true,
                MediaMask = mediaMask,
                Source = ReadManifest(Path.Combine(folder, ManifestName))
            };
        }
        catch (DirectoryNotFoundException) { return new FolderContents(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.Debug(e);
            return new FolderContents { Exists = true, Unreadable = true };
        }
    }

    private static ManifestSource? ReadManifest(string path)
    {
        try
        {
            var source = JsonConvert.DeserializeObject<AssetManifest>(File.ReadAllText(path))?.Source;
            return source?.IsValid == true ? source : null;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException or JsonException)
        {
            return null;
        }
    }
}
