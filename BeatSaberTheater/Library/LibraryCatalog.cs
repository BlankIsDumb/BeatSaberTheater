using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BeatSaberTheater.Util;
using BeatSaberTheater.Video;
using BeatSaberTheater.Video.Config;
using BeatSaberTheater.Video.Selection;
using SongCore;
using Format = BeatSaberTheater.Settings.VideoFormats.Format;

namespace BeatSaberTheater.Library;

internal sealed class LevelEntry(BeatmapLevel level, string? mapDir, bool authoring, bool isCustom)
{
    public BeatmapLevel Level { get; } = level;
    public string? MapDir { get; } = mapDir;
    public bool Authoring { get; } = authoring;
    public bool IsCustom { get; } = isCustom;
}

internal sealed class LibrarySnapshot
{
    public IReadOnlyList<LibraryAsset> Assets { get; init; } = Array.Empty<LibraryAsset>();
    public IReadOnlyDictionary<string, IReadOnlyList<string>> Users { get; init; } =
        new Dictionary<string, IReadOnlyList<string>>();
    public ISet<string> UnusedKeys { get; init; } = new HashSet<string>();
    public int MapsChecked { get; init; }
    public int MapsSkipped { get; init; }
    public int MapsUnreadable { get; init; }
    public int Unreadable { get; init; }
    public int UsageRevision { get; init; }
    public long CaptureMs { get; init; }
    public long WorkerMs { get; init; }
    public bool Complete => MapsSkipped == 0 && MapsUnreadable == 0;
}

internal sealed class LibraryCatalog
{
    private static readonly Format[] Formats = (Format[])Enum.GetValues(typeof(Format));
    private readonly VideoLoader _loader;
    private readonly AssetLibrary _library;
    private readonly DownloadRegistry _registry;
    private readonly LoggingService _log;
    private long _captureMs;

    public LibraryCatalog(VideoLoader loader, AssetLibrary library, DownloadRegistry registry, PluginConfig config,
        LoggingService log)
    {
        _loader = loader;
        _library = library;
        _registry = registry;
        _log = log;
    }

    internal IReadOnlyList<LevelEntry> CaptureLevels()
    {
        var stopwatch = Stopwatch.StartNew();
        var levels = new List<LevelEntry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var wipFolderNames = VideoLoader.WipFolderNames();
        Add(Loader.CustomLevels.Values, official: false);
        Add(Loader.CustomWIPLevels.Values, official: false);
        Add(Loader.CachedWIPLevels.Values, official: false);
        foreach (var folder in Loader.SeparateSongFolders) Add(folder.Levels.Values, official: false);
        Add(VideoLoader.GetOfficialMaps(), official: true);
        _captureMs = stopwatch.ElapsedMilliseconds;
        return levels;

        void Add(IEnumerable<BeatmapLevel> source, bool official)
        {
            foreach (var level in source)
            {
                if (!seen.Add(level.levelID)) continue;
                var mapDir = official ? null : _loader.GetMapPath(level, quiet: true);
                levels.Add(new LevelEntry(level, mapDir, VideoLoader.IsWipFolder(mapDir, wipFolderNames), !official));
            }
        }
    }

    internal Task<LibrarySnapshot> LoadAsync(IReadOnlyList<LevelEntry> levels, ISet<string> protectedKeys,
        CancellationToken token)
    {
        // Capture and dispatch run together on the main thread. The worker uses just this snapshot's timing.
        var captureMs = _captureMs;
        var usageRevision = _library.UsageRevision;
        return Task.Run(() => Scan(levels, protectedKeys, captureMs, usageRevision, token), token);
    }

    private LibrarySnapshot Scan(IReadOnlyList<LevelEntry> levels, ISet<string> protectedKeys, long captureMs,
        int usageRevision, CancellationToken token)
    {
        var stopwatch = Stopwatch.StartNew();
        var assets = _library.ListAssets(token, out var unreadable).OrderByDescending(asset => asset.NewestUtc).ToArray();
        var byKey = assets.ToDictionary(asset => asset.Key, StringComparer.Ordinal);
        var users = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var checkedMaps = 0;
        var skipped = 0;
        var unreadableMaps = 0;
        // Once per scan: most levels have no binding folder, so they need no binding probes.
        var index = LibraryPaths.BindingFolderIndex.Capture(out var indexError);
        if (indexError != null) _log.Debug($"Couldn't list binding folders, checking each map: {indexError.Message}");
        var indexMatches = 0;
        foreach (var entry in levels)
        {
            token.ThrowIfCancellationRequested();
            var mapDir = entry.MapDir;
            var authoring = entry.Authoring;
            var readFailed = false;
            IReadOnlyCollection<string>? mapConfigNames = null;
            bool wasSkipped;
            if (index == null || !entry.IsCustom || mapDir == null)
            {
                wasSkipped = entry.IsCustom && (mapDir == null || !Directory.Exists(mapDir));
            }
            else
            {
                // One filtered listing replaces the existence check and the config probes.
                wasSkipped = false;
                try
                {
                    mapConfigNames = ListMapConfigs(mapDir);
                }
                catch (DirectoryNotFoundException)
                {
                    wasSkipped = true;
                }
                catch (Exception e)
                {
                    readFailed = true;
                    _log.Debug($"Could not list {mapDir} for library usage: {e}");
                }
            }

            if (wasSkipped)
            {
                skipped++;
                mapDir = null;
                authoring = false;
                mapConfigNames = null;
            }

            try
            {
                var level = entry.Level;
                string? bindingDir = null;
                var noBindingFolder = false;
                if (!authoring)
                {
                    var primary = LibraryPaths.PrimaryBindingDir(level);
                    // Never null: the mapper, playlist and bundled layers are read only with a binding folder.
                    bindingDir = primary;
                    noBindingFolder = index != null && !index.HasPrimary(primary) && !index.HasFallback(level.levelID, out _);
                    if (index != null && !noBindingFolder) indexMatches++;
                }

                if (!authoring && !noBindingFolder)
                {
                    var primary = bindingDir!;
                    bindingDir = LibraryPaths.ChooseBindingDir(primary, LibraryPaths.FallbackBindingDir(level.levelID));
                    if (bindingDir != primary)
                    {
                        // Exists can hide an access failure. Verify the negative result before trusting bulk delete.
                        try
                        {
                            ProbeBinding(VideoLoader.GetConfigPath(primary, strict: true));
                            ProbeBinding(Path.Combine(primary, VideoOverlay.FileName));
                        }
                        catch (Exception e)
                        {
                            readFailed = true;
                            _log.Debug($"Could not check primary binding for {level.levelID}: {e}");
                        }
                    }
                }

                var layer = LayerReader.Read(_loader, authoring, mapDir, bindingDir, level, null, quiet: true,
                    skipUserLayer: noBindingFolder, mapConfigNames: mapConfigNames);
                readFailed |= layer.ReadFailed;
                VideoOverlay? overlay = null;
                if (bindingDir != null && !noBindingFolder)
                    readFailed |= VideoOverlay.TryRead(Path.Combine(bindingDir, VideoOverlay.FileName), out overlay, _log)
                        == VideoOverlay.ReadStatus.Failed;
                if (layer.Config is not { } config)
                {
                    ProtectUnresolvedOverlay();
                    continue;
                }

                TrimSpec.WarnInvalid(config.trim, layer.ConfigFile ?? layer.SourceDir, _log);

                config.Kind = layer.Kind;
                config.Source = VideoSource.Parse(config, layer.SourceDir, layer.Kind is ConfigKind.Mapper or
                    ConfigKind.Authoring ? LocalBase.Map : LocalBase.Binding);
                if (overlay != null && (!config.IsOverlayBacked || !overlay.Matches(config)))
                    ProtectUnresolvedOverlay();
                if (config.IsOverlayBacked && overlay?.Apply(config) == true) continue;

                var keys = new HashSet<string>(StringComparer.Ordinal);
                var effectiveKey = TrimSpec.EffectiveAssetKey(config);
                if (TrimSpec.EffectiveTrim(config) != null && effectiveKey != null)
                {
                    keys.Add(effectiveKey);
                }
                else
                {
                    foreach (var format in Formats)
                    {
                        var path = MediaResolver.ExplicitMediaPath(config, format);
                        var key = AssetLibrary.KeyFromMediaPath(path);
                        if (key == null && path == null && effectiveKey != null &&
                            byKey.TryGetValue(effectiveKey, out var asset) && asset.Media.Any(file => file.Format == format))
                            key = effectiveKey;
                        if (key != null) keys.Add(key);
                    }
                }

                if (keys.Count == 0) continue;
                var displayName = level.songName;
                if (level.allMappers is { Length: > 0 })
                    displayName += $" ({string.Join(", ", level.allMappers)})";
                displayName = TheaterFileHelpers.FilterEmoji(displayName);
                foreach (var key in keys)
                {
                    if (!users.TryGetValue(key, out var names)) users.Add(key, names = new List<string>());
                    names.Add(displayName);
                }

                void ProtectUnresolvedOverlay()
                {
                    if (overlay is not { offOnly: false, trimCleared: false, trim: { IsValid: true } spec }) return;
                    foreach (var asset in assets.Where(asset => asset.Trim != null &&
                        asset.Source.Identity == overlay.sourceIdentity &&
                        Sync.Trim.TrimRanges.Same(asset.Trim!.Spec.Keep, spec.Keep)))
                        protectedKeys.Add(asset.Key);
                }
            }
            catch (Exception e)
            {
                readFailed = true;
                _log.Debug($"Could not check {entry.Level.levelID} for library usage: {e}");
            }
            finally
            {
                if (readFailed) unreadableMaps++;
                if (!readFailed && !wasSkipped) checkedMaps++;
            }
        }

        if (index != null) _log.Debug($"Library scan: {indexMatches} levels have a binding folder");
        token.ThrowIfCancellationRequested();
        var unused = new HashSet<string>(assets.Select(asset => asset.Key)
            .Where(key => !users.ContainsKey(key) && !protectedKeys.Contains(key) && !_registry.IsKeyBusy(key)),
            StringComparer.Ordinal);
        return new LibrarySnapshot
        {
            Assets = assets,
            Users = users.ToDictionary(pair => pair.Key,
                pair => (IReadOnlyList<string>)pair.Value.OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray(),
                StringComparer.Ordinal),
            UnusedKeys = unused,
            MapsChecked = checkedMaps,
            MapsSkipped = skipped,
            MapsUnreadable = unreadableMaps,
            Unreadable = unreadable,
            UsageRevision = usageRevision,
            CaptureMs = captureMs,
            WorkerMs = stopwatch.ElapsedMilliseconds
        };
    }

    // Materialized here: the listing throws on its first MoveNext.
    private static List<string> ListMapConfigs(string mapDir)
    {
        var names = new List<string>(2);
        foreach (var path in Directory.EnumerateFiles(mapDir, "*-video.json"))
        {
            var name = Path.GetFileName(path);
            if (string.Equals(name, VideoLoader.LEGACY_CONFIG_FILENAME, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, VideoLoader.CONFIG_FILENAME, StringComparison.OrdinalIgnoreCase))
                names.Add(name);
        }

        return names;
    }

    private static void ProbeBinding(string path)
    {
        try { File.GetAttributes(path); }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }
}
