using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BeatSaberTheater.Library;
using BeatSaberTheater.Util;
using BeatSaberTheater.Video.Config;
using Newtonsoft.Json;
using SongCore;
using SongCore.Data;
using UnityEngine;
using Zenject;

namespace BeatSaberTheater.Video;

public class VideoLoader(LoggingService _loggingService, CustomLevelLoader _customLevelLoader) : IInitializable
{
    internal const string WIP_MAPS_FOLDER = "CustomWIPLevels";
    internal const string LEGACY_CONFIG_FILENAME = "cinema-video.json";
    internal const string CONFIG_FILENAME = "theater-video.json";

    //This should ideally be a HashSet, but there is no concurrent version of it. We also don't need the value, so use the smallest possible type.
    private static readonly ConcurrentDictionary<string, byte> MapsWithVideo = new();
    private static readonly ConcurrentDictionary<string, VideoConfig> BundledConfigs = new();

    private static readonly ConcurrentDictionary<string, int> BundledOffsets = new();
    private static readonly ConcurrentDictionary<string, float> BundledSpeeds = new();

    // Cached per menu container: a settings restart replaces the container and the objects in it. Main thread.
    private static DiContainer? _menuObjectsContainer;
    private static BeatmapLevelsModel? _beatmapLevelsModel;
    private static BeatmapLevelsEntitlementModel? _beatmapLevelsEntitlementModel;
    private static AudioClipAsyncLoader? _audioClipAsyncLoader;

    private static void RefreshMenuObjects()
    {
        var container = Plugin._menuContainer;
        if (ReferenceEquals(container, _menuObjectsContainer)) return;
        if (container == null)
        {
            _beatmapLevelsModel = null;
            _beatmapLevelsEntitlementModel = null;
            _audioClipAsyncLoader = null;
        }
        else
        {
            var model = container.Resolve<BeatmapLevelsModel>();
            var audioLoader = container.Resolve<AudioClipAsyncLoader>();
            _beatmapLevelsModel = model;
            _beatmapLevelsEntitlementModel = model._entitlements;
            _audioClipAsyncLoader = audioLoader;
        }

        _menuObjectsContainer = container;
    }

    public static BeatmapLevelsModel BeatmapLevelsModel
    {
        get
        {
            RefreshMenuObjects();
            return _beatmapLevelsModel!;
        }
    }

    private static BeatmapLevelsEntitlementModel BeatmapLevelsEntitlementModel
    {
        get
        {
            RefreshMenuObjects();
            return _beatmapLevelsEntitlementModel!;
        }
    }

    private static AudioClipAsyncLoader? AudioClipAsyncLoader
    {
        get
        {
            RefreshMenuObjects();
            return _audioClipAsyncLoader;
        }
    }

    // SongCore raises this on the main thread: read the official levels here, before the worker.
    internal static void IndexMaps(Loader? loader,
        ConcurrentDictionary<string, BeatmapLevel>? beatmapLevels)
    {
        List<BeatmapLevel> officialMaps;
        try
        {
            officialMaps = GetOfficialMaps();
        }
        catch (Exception e)
        {
            Plugin._log.Warn($"Couldn't list official levels for the video index: {e.Message}");
            officialMaps = new List<BeatmapLevel>();
        }

        Task.Run(() => IndexMapsAsync(officialMaps));
    }

    private static async Task IndexMapsAsync(List<BeatmapLevel> officialMaps)
    {
        Plugin._log.Debug("Indexing maps...");
        var stopwatch = new Stopwatch();
        stopwatch.Start();

        // Once per run: most levels have no binding folder, so they need no probe.
        var index = LibraryPaths.BindingFolderIndex.Capture(out var indexError);
        if (indexError != null)
            Plugin._log.Debug($"Couldn't list binding folders, probing each level: {indexError.Message}");

        void Action()
        {
            var options = new ParallelOptions
            { MaxDegreeOfParallelism = Math.Max(1, System.Environment.ProcessorCount / 2 - 1) };
            Parallel.ForEach(Loader.CustomLevels, options, pair => IndexMap(pair.Value, index));
            if (officialMaps.Count > 0) Parallel.ForEach(officialMaps, options, level => IndexMap(level, index));
        }

        var loadingTask = new Task(Action, CancellationToken.None);
        var loadingAwaiter = loadingTask.ConfigureAwait(false);
        loadingTask.Start();
        await loadingAwaiter;

        Plugin._log.Debug($"Indexing took {stopwatch.ElapsedMilliseconds} ms");
    }

    // Main thread. Empty when there is no menu container yet.
    internal static List<BeatmapLevel> GetOfficialMaps()
    {
        var officialMaps = new List<BeatmapLevel>();
        RefreshMenuObjects();
        if (_beatmapLevelsModel is not { } model) return officialMaps;

        void AddOfficialPackCollection(BeatmapLevelsRepository beatmapLevelsRepository)
        {
            officialMaps.AddRange(beatmapLevelsRepository.beatmapLevelPacks.SelectMany(pack => pack._beatmapLevels));
        }

        AddOfficialPackCollection(model.ostAndExtrasBeatmapLevelsRepository);
        AddOfficialPackCollection(model.dlcBeatmapLevelsRepository);

        return officialMaps;
    }

    private static void IndexMap(BeatmapLevel level, LibraryPaths.BindingFolderIndex? index)
    {
        if (index == null)
        {
            SetIndexed(level.levelID, File.Exists(GetConfigPath(GetTheaterLevelPath(level))) ||
                File.Exists(GetConfigPath(LibraryPaths.FallbackBindingDir(level.levelID))));
            return;
        }

        var primary = GetTheaterLevelPath(level);
        var hasVideo = index.HasPrimary(primary) && File.Exists(GetConfigPath(primary));
        if (!hasVideo && index.HasFallback(level.levelID, out var fallback))
            hasVideo = File.Exists(GetConfigPath(fallback!));
        SetIndexed(level.levelID, hasVideo);
    }

    internal static void SetIndexed(string levelId, bool hasVideo)
    {
        if (hasVideo) MapsWithVideo.TryAdd(levelId, 0);
        else MapsWithVideo.TryRemove(levelId, out _);
    }

    public static string GetConfigPath(string levelPath) => GetConfigPath(levelPath, strict: false);

    internal static string GetConfigPath(string levelPath, bool strict)
    {
        var legacyConfigPath = Path.Combine(levelPath, LEGACY_CONFIG_FILENAME);
        if (strict)
        {
            // A legacy file must not be mistaken for absence when checking usage or updating a WIP config.
            try
            {
                File.GetAttributes(legacyConfigPath);
                return legacyConfigPath;
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
        else if (File.Exists(legacyConfigPath))
        {
            return legacyConfigPath;
        }

        return Path.Combine(levelPath, CONFIG_FILENAME);
    }

    private static string GetBundledConfigKey(BeatmapLevel level)
    {
        return !level.hasPrecalculatedData
            ? level.levelID
            : TheaterFileHelpers.ReplaceIllegalFilesystemChars(level.songName.Trim());
    }

    public int? GetBundledConfigOffset(BeatmapLevel level)
    {
        return BundledOffsets.TryGetValue(GetBundledConfigKey(level), out var offset) ? offset : null;
    }

    public float? GetBundledConfigSpeed(BeatmapLevel level)
    {
        return BundledSpeeds.TryGetValue(GetBundledConfigKey(level), out var speed) ? speed : null;
    }

    internal VideoConfig? GetConfigFromBundledConfigs(BeatmapLevel level) =>
        BundledConfigs.TryGetValue(GetBundledConfigKey(level), out var config) ? config : null;

    public static bool IsDlcSong(BeatmapLevel level)
    {
        return level.GetType() == typeof(BeatmapLevelSO);
    }

    // The game's loader counts references per clip. Every successful load returns the handle that releases it.
    public static async Task<(AudioClip? Clip, SongAudioLoad? Load)> GetAudioClipForLevel(BeatmapLevel level)
    {
        if (IsDlcSong(level))
        {
            var beatmapLevelLoader = (BeatmapLevelLoader)BeatmapLevelsModel.levelLoader;
            if (beatmapLevelLoader._loadedBeatmapLevelDataCache.TryGetFromCache(level.levelID, out var beatmapLevelData) &&
                AudioClipAsyncLoader is { } songLoader)
            {
                Plugin._log.Debug("Getting audio clip from async cache");
                var songClip = await songLoader.LoadSong(beatmapLevelData);
                return songClip == null ? (null, null) : (songClip, new SongAudioLoad(songLoader, null, beatmapLevelData));
            }
        }

        return await LoadAudioClipAsync(level);
    }

    private static async Task<(AudioClip? Clip, SongAudioLoad? Load)> LoadAudioClipAsync(BeatmapLevel level)
    {
        var audioLoader = AudioClipAsyncLoader;
        var loaderTask = audioLoader?.LoadPreview(level);
        if (loaderTask == null)
        {
            Plugin._log.Error("AudioClipAsyncLoader.LoadPreview() failed");
            return (null, null);
        }

        var clip = await loaderTask;
        return clip == null ? (null, null) : (clip, new SongAudioLoad(audioLoader!, level, null));
    }

    public static async Task<EntitlementStatus> GetEntitlementForLevel(BeatmapLevel level)
    {
        return await BeatmapLevelsEntitlementModel.GetLevelEntitlementStatusAsync(level.levelID,
            CancellationToken.None);
    }

    public static bool LevelHasVideo(BeatmapLevel level)
    {
        return MapsWithVideo.ContainsKey(level.levelID);
    }

    public string? GetMapPath(BeatmapLevel level, bool quiet = false)
    {
        // OST/base-game levels aren't custom levels and have no entry here
        if (!_customLevelLoader._loadedBeatmapSaveData.TryGetValue(level.levelID, out var loadedSaveData))
            return null;

        var mapPath = loadedSaveData.customLevelFolderInfo.folderPath;
        if (!quiet) _loggingService.Debug($"Found map: {mapPath}");

        return mapPath;
    }

    public static string GetTheaterLevelPath(BeatmapLevel level) => LibraryPaths.PrimaryBindingDir(level);

    internal static bool IsWipFolder(string? path) => path != null &&
        (path.Contains(WIP_MAPS_FOLDER) || IsWipFolder(path, WipFolderNames()));

    // The separate WIP song folders' names, for callers that check many paths at once.
    internal static string[] WipFolderNames() => Loader.SeparateSongFolders
        .Where(folder => folder.SongFolderEntry.Pack == FolderLevelPack.CustomWIPLevels || folder.SongFolderEntry.WIP)
        .Select(folder => new DirectoryInfo(folder.SongFolderEntry.Path).Name).ToArray();

    internal static bool IsWipFolder(string? path, string[] wipFolderNames) => path != null &&
        (path.Contains(WIP_MAPS_FOLDER) || wipFolderNames.Any(path.Contains));

    internal VideoConfig? LoadConfig(string configPath, bool quiet = false) =>
        LoadConfig(configPath, quiet, out _);

    internal VideoConfig? LoadConfig(string configPath, bool quiet, out bool failed)
    {
        failed = false;

        VideoConfig? videoConfig;
        try
        {
            var json = File.ReadAllText(configPath);
            if (!quiet)
            {
                _loggingService.Debug($"Config path: {configPath}");
                _loggingService.Debug($"Config json: {json}");
            }
            videoConfig = JsonConvert.DeserializeObject<VideoConfig>(json);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (JsonException e)
        {
            // The file was read, but it isn't a config. Selection skips it, so it counts as absent rather than
            // unreadable: an unreadable map would keep the library scan incomplete for good.
            WarnBrokenConfig(configPath, e.Message);
            return null;
        }
        catch (Exception e)
        {
            failed = true;
            _loggingService.Error($"Error reading video json {configPath}:");
            _loggingService.Error(e);
            return null;
        }

        if (videoConfig == null) WarnBrokenConfig(configPath, "the file holds no config");

        return videoConfig;
    }

    private readonly ConcurrentDictionary<string, byte> _brokenConfigWarnings = new(StringComparer.OrdinalIgnoreCase);

    private void WarnBrokenConfig(string configPath, string reason)
    {
        // Once per file per session; the library scan reads every map's config on each open.
        if (_brokenConfigWarnings.TryAdd(configPath, 0))
            _loggingService.Warn($"Ignoring a video config that isn't valid JSON ({reason}): {configPath}");
    }

    public void Initialize()
    {
        // The defaults are static: a settings restart's new container doesn't parse them again.
        if (!BundledConfigs.IsEmpty) return;

        // Read the embedded defaults synchronously through their resource stream at app initialization.
        using var stream = Assembly.GetExecutingAssembly()
            .GetManifestResourceStream("BeatSaberTheater.Resources.configs.json");
        if (stream == null)
        {
            _loggingService.Error("Missing bundled configs resource");
            return;
        }

        using var reader = new StreamReader(stream, Encoding.UTF8);
        var configs = JsonConvert.DeserializeObject<BundledConfig[]>(reader.ReadToEnd());
        if (configs == null)
        {
            _loggingService.Error("Failed to deserialize bundled configs");
            return;
        }

        foreach (var config in configs)
        {
            BundledConfigs.TryAdd(config.levelID, config.config);
            BundledOffsets.TryAdd(config.levelID, config.config.offset);
            BundledSpeeds.TryAdd(config.levelID, config.config.PlaybackSpeed);
        }
    }
}

// One outstanding reference on the game's audio clip cache, released with the call matching the load.
public sealed class SongAudioLoad
{
    private readonly AudioClipAsyncLoader _loader;
    private readonly BeatmapLevel? _level;
    private readonly IBeatmapLevelData? _data;
    private bool _released;

    internal SongAudioLoad(AudioClipAsyncLoader loader, BeatmapLevel? level, IBeatmapLevelData? data)
    {
        _loader = loader;
        _level = level;
        _data = data;
    }

    public string Description => _data != null ? "LoadSong" : $"LoadPreview {_level?.levelID}";

    // Once per load, never more.
    public void Release()
    {
        if (_released) return;
        _released = true;
        if (_data != null) _loader.UnloadSong(_data);
        else if (_level != null) _loader.UnloadPreview(_level);
    }
}

[Serializable]
internal class BundledConfig
{
    public string levelID = null!;
    public VideoConfig config = null!;
}
