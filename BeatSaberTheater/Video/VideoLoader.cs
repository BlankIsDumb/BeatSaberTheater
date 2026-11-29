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

    // Plugin.OnDisable still uses this entry point. The selection service owns the actual watchers.
    internal static event Action? WatcherShutdownRequested;
    public static void StopFileSystemWatcher() => WatcherShutdownRequested?.Invoke();

    private static BeatmapLevelsModel? _beatmapLevelsModel;

    public static BeatmapLevelsModel BeatmapLevelsModel
    {
        get
        {
            if (_beatmapLevelsModel == null) _beatmapLevelsModel = Plugin._menuContainer.Resolve<BeatmapLevelsModel>();

            return _beatmapLevelsModel;
        }
    }

    private static BeatmapLevelsEntitlementModel? _beatmapLevelsEntitlementModel;

    private static BeatmapLevelsEntitlementModel BeatmapLevelsEntitlementModel
    {
        get
        {
            if (_beatmapLevelsEntitlementModel == null)
                _beatmapLevelsEntitlementModel = BeatmapLevelsModel._entitlements;

            return _beatmapLevelsEntitlementModel;
        }
    }

    private static AudioClipAsyncLoader AudioClipAsyncLoader
    {
        get
        {
            if (_audioClipAsyncLoader == null)
                _audioClipAsyncLoader = Plugin._menuContainer.Resolve<AudioClipAsyncLoader>();

            return _audioClipAsyncLoader;
        }
    }

    private static AudioClipAsyncLoader? _audioClipAsyncLoader;

    internal static void IndexMaps(Loader? loader,
        ConcurrentDictionary<string, BeatmapLevel>? beatmapLevels)
    {
        Task.Run(IndexMapsAsync);
    }

    private static async Task IndexMapsAsync()
    {
        Plugin._log.Debug("Indexing maps...");
        var stopwatch = new Stopwatch();
        stopwatch.Start();

        var officialMaps = GetOfficialMaps();

        void Action()
        {
            var options = new ParallelOptions
            { MaxDegreeOfParallelism = Math.Max(1, System.Environment.ProcessorCount / 2 - 1) };
            Parallel.ForEach(Loader.CustomLevels, options, IndexMap);
            if (officialMaps.Count > 0) Parallel.ForEach(officialMaps, options, IndexMap);
        }

        var loadingTask = new Task(Action, CancellationToken.None);
        var loadingAwaiter = loadingTask.ConfigureAwait(false);
        loadingTask.Start();
        await loadingAwaiter;

        Plugin._log.Debug($"Indexing took {stopwatch.ElapsedMilliseconds} ms");
    }

    internal static List<BeatmapLevel> GetOfficialMaps()
    {
        var officialMaps = new List<BeatmapLevel>();

        void AddOfficialPackCollection(BeatmapLevelsRepository beatmapLevelsRepository)
        {
            officialMaps.AddRange(beatmapLevelsRepository.beatmapLevelPacks.SelectMany(pack => pack._beatmapLevels));
        }

        AddOfficialPackCollection(BeatmapLevelsModel.ostAndExtrasBeatmapLevelsRepository);
        AddOfficialPackCollection(BeatmapLevelsModel.dlcBeatmapLevelsRepository);

        return officialMaps;
    }

    private static void IndexMap(KeyValuePair<string, BeatmapLevel> levelKeyValuePair)
    {
        IndexMap(levelKeyValuePair.Value);
    }

    private static void IndexMap(BeatmapLevel level)
    {
        SetIndexed(level.levelID, File.Exists(GetConfigPath(GetTheaterLevelPath(level))) ||
            File.Exists(GetConfigPath(LibraryPaths.FallbackBindingDir(level.levelID))));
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

    public static async Task<AudioClip?> GetAudioClipForLevel(BeatmapLevel level)
    {
        if (!IsDlcSong(level)) return await LoadAudioClipAsync(level);

        var beatmapLevelLoader = (BeatmapLevelLoader)BeatmapLevelsModel.levelLoader;
        if (beatmapLevelLoader._loadedBeatmapLevelDataCache.TryGetFromCache(level.levelID, out var beatmapLevelData))
        {
            Plugin._log.Debug("Getting audio clip from async cache");
            return await _audioClipAsyncLoader.LoadSong(beatmapLevelData);
        }

        return await LoadAudioClipAsync(level);
    }

    private static async Task<AudioClip?> LoadAudioClipAsync(BeatmapLevel level)
    {
        var loaderTask = AudioClipAsyncLoader?.LoadPreview(level);
        if (loaderTask == null)
        {
            Plugin._log.Error("AudioClipAsyncLoader.LoadPreview() failed");
            return null;
        }

        return await loaderTask;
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
        (path.Contains(WIP_MAPS_FOLDER) || Loader.SeparateSongFolders.Any(folder =>
            (folder.SongFolderEntry.Pack == FolderLevelPack.CustomWIPLevels || folder.SongFolderEntry.WIP) &&
            path.Contains(new DirectoryInfo(folder.SongFolderEntry.Path).Name)));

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

[Serializable]
internal class BundledConfig
{
    public string levelID = null!;
    public VideoConfig config = null!;
}
