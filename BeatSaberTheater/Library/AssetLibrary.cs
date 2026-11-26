using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading;
using BeatSaberTheater.Util;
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

internal sealed class AssetLibrary
{
    private readonly LoggingService _log;
    internal const string BlockedMessage = "Video library folder can't be verified (see log)";
    private const string ManifestName = "asset.json";
    private static readonly string[] MediaNames = { "video.mp4", "video.vp9.mp4", "video.webm" };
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
        public bool HasMedia;
        public bool Unreadable;
        public ManifestSource? Source;
    }

    public AssetLibrary(LoggingService log)
    {
        _log = log;
    }

    public object KeyLock(string key) => _keyLocks.GetOrAdd(key, _ => new object());

    public AssetFolderState GetState(VideoSource source)
    {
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

        return Classify(source, key, contents);
    }

    public bool TryGetPresent(VideoSource source, Format format, out string path)
    {
        path = "";
        if (source.AssetKey is not { } key || GetState(source) != AssetFolderState.Verified) return false;
        var candidate = LibraryPaths.AssetMediaPath(key, format);
        if (!File.Exists(candidate)) return false;
        path = candidate;
        return true;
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

    public bool DeleteMedia(VideoSource source, Format format, out string? error)
    {
        var key = source.AssetKey!;
        lock (KeyLock(key))
        {
            error = null;
            try
            {
                if (Classify(source, key, ReadFolder(key)) != AssetFolderState.Verified)
                {
                    error = BlockedMessage;
                    return false;
                }

                var folder = LibraryPaths.AssetDir(key);
                File.Delete(LibraryPaths.AssetMediaPath(key, format));
                if (!MediaNames.Any(name => File.Exists(Path.Combine(folder, name))))
                {
                    File.Delete(Path.Combine(folder, ManifestName));
                    if (!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
                }

                return true;
            }
            catch (Exception e)
            {
                _log.Error(e);
                error = e.Message;
                return false;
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

            var hasMedia = false;
            foreach (var path in files)
            {
                if (!MediaNames.Contains(Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)) continue;
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    return new FolderContents { Exists = true, Unreadable = true };
                hasMedia = true;
            }

            return new FolderContents
            {
                Exists = true,
                HasMedia = hasMedia,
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
