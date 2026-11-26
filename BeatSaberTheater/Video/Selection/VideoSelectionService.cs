using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using BeatSaberTheater.Download;
using BeatSaberTheater.Library;
using BeatSaberTheater.Util;
using BeatSaberTheater.Video.Config;
using IPA.Utilities.Async;
using Newtonsoft.Json;
using SongCore;
using SongCore.Data;
using Zenject;
using Format = BeatSaberTheater.Settings.VideoFormats.Format;

namespace BeatSaberTheater.Video.Selection;

internal enum SelectionChangeReason { Selected, Rebuilt, FormatChanged, JobProgress, JobEnded, SearchSaved, Trashed, VideoDeleted }

internal sealed class DeleteVideoTicket
{
    public DeleteVideoTicket(int generation, string? levelId, Resolution resolution)
    {
        Generation = generation;
        LevelId = levelId;
        Format = resolution.Format;
        Path = resolution.Path!;
        Owner = resolution.Owner;
    }

    public int Generation { get; }
    public string? LevelId { get; }
    public Format Format { get; }
    public string Path { get; }
    public MediaOwner Owner { get; }
}

internal sealed partial class VideoSelectionService : IInitializable, IDisposable
{
    internal const string SelectionChangedNote = "The selection changed, so nothing was deleted.";
    internal const string DeleteFailedNote = "Couldn't delete the video. See the log.";
    private const string OverlayName = "theater-overlay.json";
    private readonly PluginConfig _config;
    private readonly VideoLoader _loader;
    private readonly AssetLibrary _library;
    private readonly DownloadRegistry _registry;
    private readonly LoggingService _log;
    private readonly TheaterCoroutineStarter _coroutines;
    private BeatmapLevel? _rawLevel;
    private BeatmapLevel? _playlistWrapper;
    private ExtraSongDataArgs? _difficulty;
    private string? _mapDir;
    private string? _editorDir;
    private string? _primaryDir;
    private string? _fallbackDir;
    private string? _bindingDir;
    private bool _authoring;
    private bool _disposed;

    public VideoSelectionService(PluginConfig config, VideoLoader loader, AssetLibrary library, DownloadRegistry registry,
        LoggingService log, TheaterCoroutineStarter coroutines)
    {
        _config = config;
        _loader = loader;
        _library = library;
        _registry = registry;
        _log = log;
        _coroutines = coroutines;
    }

    public event Action<VideoConfig?, SelectionChangeReason>? Changed;

    // The menu retires playback synchronously, after validation and before the worker deletes the file.
    public event Action? BeforeVideoDelete;
    public event Action<string>? VideoDeleteFailed;
    public BeatmapLevel? CurrentLevel { get; private set; }
    public VideoConfig? Current { get; private set; }
    public int Generation { get; private set; }

    public void Initialize()
    {
        VideoLoader.WatcherShutdownRequested += DisposeWatchers;
        Events.DifficultySelected += SetDifficulty;
        _registry.JobUpdated += OnJobUpdated;
        _registry.JobEnded += OnJobEnded;
    }

    public void Dispose()
    {
        _disposed = true;
        VideoLoader.WatcherShutdownRequested -= DisposeWatchers;
        Events.DifficultySelected -= SetDifficulty;
        _registry.JobUpdated -= OnJobUpdated;
        _registry.JobEnded -= OnJobEnded;
        DisposeWatchers();
    }

    public void SelectLevel(BeatmapLevel? rawLevel) => SelectLevel(rawLevel, false);

    private void SelectLevel(BeatmapLevel? rawLevel, bool force)
    {
        var level = rawLevel;
        BeatmapLevel? wrapper = null;
        if (InstalledMods.BeatSaberPlaylistsLib)
        {
            if (rawLevel.IsPlaylistLevel()) wrapper = rawLevel;
            level = rawLevel.GetLevelFromPlaylistIfAvailable();
        }

        // Ignore the duplicate bare-level event after selecting a playlist song. A different wrapper
        // is a real new selection even when it shares the underlying BeatmapLevel instance.
        if (!force && level == CurrentLevel && _playlistWrapper != null && wrapper == null) return;

        if (level?.levelID != CurrentLevel?.levelID) _difficulty = null;
        _rawLevel = rawLevel;
        _playlistWrapper = wrapper;
        _editorDir = null;
        CurrentLevel = level;
        ResetSelection();
    }

    public void SelectEditor(string originalPath)
    {
        _rawLevel = null;
        _playlistWrapper = null;
        _difficulty = null;
        _editorDir = originalPath;
        CurrentLevel = null;
        ResetSelection();
    }

    public void Reselect()
    {
        if (_editorDir != null) SelectEditor(_editorDir);
        else SelectLevel(_rawLevel, true);
    }

    private void ResetSelection()
    {
        DisposeWatchers();
        _mapDir = null;
        _authoring = false;
        _primaryDir = _fallbackDir = _bindingDir = null;
        if (_config.TheaterActive)
        {
            _mapDir = _editorDir ?? (CurrentLevel == null ? null : _loader.GetMapPath(CurrentLevel));
            _authoring = _editorDir != null || IsWipFolder(_mapDir);
            if (!_authoring && CurrentLevel is { } level)
            {
                _primaryDir = LibraryPaths.PrimaryBindingDir(level);
                _fallbackDir = LibraryPaths.FallbackBindingDir(level.levelID);
                _bindingDir = HasBinding(_primaryDir) || !HasBinding(_fallbackDir) ? _primaryDir : _fallbackDir;
            }
        }

        Rebuild(SelectionChangeReason.Selected);
        ArmWatchers();
    }

    private static bool IsWipFolder(string? path) => path != null &&
        (path.Contains(VideoLoader.WIP_MAPS_FOLDER) || Loader.SeparateSongFolders.Any(folder =>
            (folder.SongFolderEntry.Pack == FolderLevelPack.CustomWIPLevels || folder.SongFolderEntry.WIP) &&
            path.Contains(new DirectoryInfo(folder.SongFolderEntry.Path).Name)));

    private static bool HasBinding(string dir) =>
        File.Exists(VideoLoader.GetConfigPath(dir)) || File.Exists(Path.Combine(dir, OverlayName));

    private void Rebuild(SelectionChangeReason reason, bool notify = true)
    {
        Generation++;
        Current = _config.TheaterActive ? BuildEffective() : null;
        ResolveCurrent();
        _log.Info($"Video selection ({reason}): {Current?.Kind ?? ConfigKind.None}, " +
                  $"{Current?.Source.Kind ?? VideoSourceKind.None}, {Current?.Resolution.State ?? ResolveState.None}");
        if (notify) Changed?.Invoke(Current, reason);
    }

    private VideoConfig? BuildEffective()
    {
        VideoConfig? layer = null;
        var kind = ConfigKind.None;
        string? file = null;
        var sourceDir = _bindingDir;
        if (_authoring && _mapDir != null)
        {
            sourceDir = _mapDir;
            file = VideoLoader.GetConfigPath(_mapDir);
            layer = _loader.LoadConfig(file);
            kind = ConfigKind.Authoring;
        }
        else if (CurrentLevel is { } level && _bindingDir != null)
        {
            file = VideoLoader.GetConfigPath(_bindingDir);
            layer = _loader.LoadConfig(file);
            kind = ConfigKind.User;
            if (layer == null && _mapDir != null)
            {
                file = VideoLoader.GetConfigPath(_mapDir);
                layer = _loader.LoadConfig(file);
                kind = ConfigKind.Mapper;
                sourceDir = _mapDir;
            }

            if (layer == null)
            {
                file = null;
                sourceDir = _bindingDir;
                if (InstalledMods.BeatSaberPlaylistsLib && _playlistWrapper != null &&
                    _playlistWrapper.TryGetPlaylistLevelConfig(out layer))
                {
                    kind = ConfigKind.Playlist;
                }
                else
                {
                    layer = _loader.GetConfigFromBundledConfigs(level);
                    kind = ConfigKind.Bundled;
                }
            }
        }

        if (layer == null) return null;
        var copy = JsonConvert.DeserializeObject<VideoConfig>(JsonConvert.SerializeObject(layer))!;
        copy.Kind = kind;
        copy.SourceDir = sourceDir;
        copy.BindingDir = _bindingDir;
        copy.ConfigFilePath = file;
        copy.IsWipLevel = _authoring;
        copy.LevelId = CurrentLevel?.levelID;
        copy.SelectionGeneration = Generation;
        if (kind == ConfigKind.Bundled) copy.bundledConfig = true;
        copy.Source = VideoSource.Parse(copy, sourceDir, kind is ConfigKind.Mapper or ConfigKind.Authoring
            ? LocalBase.Map : LocalBase.Binding);

        if (copy.IsOverlayBacked)
        {
            copy.SourceBaselineOffset = copy.userSettings?.originalOffset ?? copy.offset;
            copy.SourceBaselineSpeed = copy.userSettings?.originalPlaybackSpeed ?? copy.PlaybackSpeed;
            ApplyOverlay(copy);
        }

        ApplyDifficulty(copy);
        return copy;
    }

    private void ApplyOverlay(VideoConfig copy)
    {
        var path = Path.Combine(_bindingDir!, OverlayName);
        if (!File.Exists(path)) return;

        try
        {
            var overlay = JsonConvert.DeserializeObject<VideoOverlay>(File.ReadAllText(path));
            if (overlay != null && !string.IsNullOrEmpty(overlay.sourceIdentity) &&
                string.Equals(overlay.sourceIdentity, copy.Source.Identity, StringComparison.Ordinal))
            {
                copy.offset = overlay.offset;
                copy.playbackSpeed = overlay.playbackSpeed;
                (copy.userSettings ??= new UserSettings()).customOffset = overlay.customOffset;
                return;
            }
        }
        catch (Exception e)
        {
            _log.Debug(e.ToString());
        }

        _log.Info($"Ignored invalid video overlay: {path}");
    }

    public void SetDifficulty(ExtraSongDataArgs args)
    {
        _difficulty = args;
        if (Current != null) ApplyDifficulty(Current);
    }

    private void ApplyDifficulty(VideoConfig config)
    {
        config.PlaybackDisabledByMissingSuggestion = SuggestionGate.IsBlocked(config.IsWipLevel,
            _difficulty?.SongData, _difficulty?.SelectedDifficultyData);
    }

    public VideoConfig? EnsureGameplaySelection(BeatmapLevel level, BeatmapKey key)
    {
        // Editor playtests use the explicit working folder and do not have a menu BeatmapLevel selection.
        if (_editorDir != null && TheaterFileHelpers.IsInEditor()) return Current;
        if (CurrentLevel?.levelID != level.levelID) SelectLevel(level, true);
        if (level.hasPrecalculatedData)
        {
            SetDifficulty(new ExtraSongDataArgs(null, null));
        }
        else
        {
            var song = Collections.GetCustomLevelSongData(Collections.GetCustomLevelHash(level.levelID));
            SetDifficulty(new ExtraSongDataArgs(song, Collections.GetCustomLevelSongDifficultyData(key)));
        }

        return Current;
    }

    public void OnFormatChanged()
    {
        if (_debounce != null)
        {
            _coroutines.StopCoroutine(_debounce);
            _debounce = null;
            _changedPaths.Clear();
            Rebuild(SelectionChangeReason.FormatChanged);
            return;
        }

        Generation++;
        if (Current is { } video)
        {
            video.SelectionGeneration = Generation;
            video.ErrorMessage = null;
        }

        ResolveCurrent();
        Changed?.Invoke(Current, SelectionChangeReason.FormatChanged);
    }

    public bool SaveSync(out string? error)
    {
        error = null;
        if (Current is not { } video) return false;
        try
        {
            if (video.IsOverlayBacked)
            {
                if (video.Source.Identity is not { } identity)
                {
                    _log.Warn("Video source has no identity; sync overlay was not saved.");
                    error = "This video has no source to save sync settings for.";
                    return false;
                }

                var overlay = new VideoOverlay
                {
                    sourceIdentity = identity, offset = video.offset, playbackSpeed = video.PlaybackSpeed,
                    customOffset = video.userSettings?.customOffset == true
                };
                WriteBinding(OverlayName, Serialize(overlay));
                video.BindingDir = _bindingDir;
            }
            else if (video.Kind == ConfigKind.User)
            {
                var path = WriteBinding(Path.GetFileName(video.ConfigFilePath!), Serialize(video));
                video.BindingDir = video.SourceDir = _bindingDir;
                video.ConfigFilePath = path;
            }
            else if (video.Kind == ConfigKind.Authoring)
            {
                video.configByMapper = true;
                WriteTracked(video.ConfigFilePath ?? VideoLoader.GetConfigPath(video.SourceDir!), Serialize(video));
            }
            else return false;

            return true;
        }
        catch (Exception e)
        {
            _log.Error(e);
            error = e.Message;
            return false;
        }
    }

    public bool SaveSearchChoice(YTResult result, out string? error)
    {
        error = null;
        if (!_config.TheaterActive || (!_authoring && _bindingDir == null))
        {
            error = "No map or editor folder is selected.";
            _log.Info(error);
            return false;
        }

        try
        {
            var video = new VideoConfig(result);
            if (_authoring)
            {
                video.configByMapper = true;
                WriteTracked(VideoLoader.GetConfigPath(_mapDir!), Serialize(video));
            }
            else
            {
                var filename = Path.GetFileName(VideoLoader.GetConfigPath(_bindingDir!));
                WriteBinding(filename, Serialize(video));
            }
        }
        catch (Exception e)
        {
            _log.Error(e);
            error = e.Message;
            return false;
        }

        Rebuild(SelectionChangeReason.SearchSaved, false);
        if (Current?.Resolution.State == ResolveState.Missing)
        {
            StartJob(Current);
            ResolveCurrent();
        }

        Changed?.Invoke(Current, SelectionChangeReason.SearchSaved);
        if (!_authoring && CurrentLevel is { } level) VideoLoader.SetIndexed(level.levelID, true);
        return true;
    }

    private static string Serialize(object value) => JsonConvert.SerializeObject(value, Formatting.Indented);

    private string WriteBinding(string filename, string text)
    {
        var dir = _bindingDir!;
        var path = Path.Combine(dir, filename);
        try
        {
            WriteBindingPath(dir, path, text);
            return path;
        }
        catch (PathTooLongException) when (_fallbackDir != null && !SamePath(dir, _fallbackDir))
        {
            dir = _fallbackDir;
            path = Path.Combine(dir, filename);
            WriteBindingPath(dir, path, text);
            _bindingDir = dir;
            return path;
        }
    }

    private void WriteBindingPath(string dir, string path, string text)
    {
        if (Path.GetFullPath(dir).Length >= 248 || Path.GetFullPath(path).Length >= 260 ||
            AtomicFile.TempPathLength(dir) >= 260)
            throw new PathTooLongException($"Binding path is too long: {path}");
        if (IsLinkedBindingFolder(dir))
            throw new IOException($"Binding folder is a link, not written: {dir}");
        WriteTracked(path, text);
        ArmWatchers();
    }

    private static bool IsLinkedBindingFolder(string dir)
    {
        try
        {
            var parent = Path.GetDirectoryName(dir);
            // Check _byid even when this level's folder has yet to be created.
            return (parent != null && SamePath(parent, Path.Combine(LibraryPaths.TheaterOstRoot, "_byid")) &&
                    HasReparsePoint(parent)) || HasReparsePoint(dir);
        }
        catch (Exception)
        {
            return true;
        }

        static bool HasReparsePoint(string path)
        {
            try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
        }
    }

    public bool Trash(out string? error)
    {
        error = null;
        if (Current is not { Kind: ConfigKind.User } video || CurrentLevel is not { } level)
        {
            _log.Info("Refused Trash because the selection is not a user config.");
            return false;
        }

        var folders = new[] { _primaryDir!, _fallbackDir! };
        var failures = new List<string>();
        var unlinkedFolders = new List<string>();
        foreach (var dir in folders)
        {
            if (IsLinkedBindingFolder(dir))
            {
                var failure = $"linked folder not touched: {dir}";
                failures.Add(failure);
                _log.Warn(failure);
            }
            else
            {
                unlinkedFolders.Add(dir);
            }
        }

        var files = unlinkedFolders.SelectMany(dir => new[]
        {
            Path.Combine(dir, VideoLoader.LEGACY_CONFIG_FILENAME), Path.Combine(dir, VideoLoader.CONFIG_FILENAME)
        }).OrderBy(path => SamePath(path, video.ConfigFilePath));
        foreach (var path in files)
        {
            try
            {
                File.Delete(path);
                _writtenHashes[Path.GetFullPath(path)] = null;
            }
            catch (DirectoryNotFoundException) { }
            catch (Exception e)
            {
                failures.Add(e.Message);
                _log.Error($"Trash could not remove {path}: {e}");
            }
        }

        foreach (var dir in unlinkedFolders)
        {
            try
            {
                if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
            }
            catch (DirectoryNotFoundException) { }
            catch (Exception e)
            {
                failures.Add(e.Message);
                _log.Warn($"Trash could not remove the empty binding folder {dir}: {e}");
            }
        }

        VideoLoader.SetIndexed(level.levelID, folders.Any(dir => File.Exists(VideoLoader.GetConfigPath(dir))));
        _log.Info($"Trash for {level.levelID} ({failures.Count} failures)");
        Rebuild(SelectionChangeReason.Trashed);
        if (failures.Count == 0) return true;
        error = string.Join(System.Environment.NewLine, failures);
        return false;
    }

    // Trash on a WIP (or editor) map: deletes the map folder's own video config, both names so a shadowed one can't
    // reappear. The menu confirms first. Media is never touched.
    public bool TrashAuthoring(out string? error)
    {
        error = null;
        if (Current is not { Kind: ConfigKind.Authoring } || _mapDir == null)
        {
            _log.Info("Refused WIP Trash because the selection is not a WIP map config.");
            return false;
        }

        var failures = new List<string>();
        foreach (var name in new[] { VideoLoader.LEGACY_CONFIG_FILENAME, VideoLoader.CONFIG_FILENAME })
        {
            var path = Path.Combine(_mapDir, name);
            try
            {
                if (!File.Exists(path)) continue;
                File.Delete(path);
                _writtenHashes[Path.GetFullPath(path)] = null;
            }
            catch (Exception e)
            {
                failures.Add(e.Message);
                _log.Error($"WIP Trash could not remove {path}: {e}");
            }
        }

        _log.Info($"WIP Trash for {_mapDir} ({failures.Count} failures)");
        Rebuild(SelectionChangeReason.Trashed);
        if (failures.Count == 0) return true;
        error = string.Join(System.Environment.NewLine, failures);
        return false;
    }

    public DeleteVideoTicket? CaptureDeleteVideo() =>
        Current?.Resolution is { State: ResolveState.Present, Owner: MediaOwner.Library or MediaOwner.TheaterLegacy } resolution
            ? new DeleteVideoTicket(Generation, Current.LevelId, resolution)
            : null;

    public bool ConfirmDeleteVideo(DeleteVideoTicket ticket, out string? note)
    {
        if (_debounce != null)
        {
            _log.Info("Refused Delete Video because a config change is pending.");
            note = SelectionChangedNote;
            return false;
        }

        var video = Current;
        var resolution = video == null ? null : MediaResolver.Resolve(video, _config.Format, _library, _registry);
        if (video == null || Generation != ticket.Generation || video.LevelId != ticket.LevelId ||
            resolution?.State != ResolveState.Present || resolution.Format != ticket.Format ||
            resolution.Owner != ticket.Owner || !SamePath(resolution.Path, ticket.Path))
        {
            _log.Info("Refused Delete Video because the selection or its media changed.");
            note = SelectionChangedNote;
            return false;
        }

        note = null;
        BeforeVideoDelete?.Invoke();
        _log.Info($"Delete Video ({ticket.Owner}): {ticket.Path}");
        if (ticket.Owner == MediaOwner.Library)
        {
            // Publishing holds the same key lock. Waiting for that lock is worker-thread work.
            _ = Task.Run(() =>
            {
                var deleted = _library.DeleteMedia(video.Source, ticket.Format, out var error);
                if (!deleted) _log.Error($"Delete Video failed: {error}");
                UnityMainThreadTaskScheduler.Factory.StartNew(() =>
                {
                    if (_disposed) return;
                    if (Current?.Source.AssetKey == video.Source.AssetKey && _config.Format == ticket.Format)
                        Rebuild(SelectionChangeReason.VideoDeleted);
                    if (!deleted && Current?.LevelId == ticket.LevelId && _config.Format == ticket.Format)
                        VideoDeleteFailed?.Invoke(DeleteFailedNote);
                });
            });
            return true;
        }

        try
        {
            if (!LibraryPaths.IsTheaterLegacyMedia(ticket.Path))
            {
                _log.Info($"Refused Delete Video for unmanaged path: {ticket.Path}");
                note = SelectionChangedNote;
                return false;
            }

            File.Delete(ticket.Path);
            if (video.Kind == ConfigKind.User &&
                video.DownloadedFormats.TryGetValue(ticket.Format, out var configuredPath) &&
                SamePath(configuredPath, ticket.Path))
            {
                video.DownloadedFormats.Remove(ticket.Format);
                if (!SaveSync(out var error)) throw new IOException(error);
            }
        }
        catch (Exception e)
        {
            _log.Error(e);
            note = DeleteFailedNote;
        }

        Rebuild(SelectionChangeReason.VideoDeleted);
        return note == null;
    }

    public void StartDownloadForCurrent()
    {
        if (Current is not { Resolution.State: ResolveState.Missing } video) return;
        video.ErrorMessage = null;
        StartJob(video);
        ResolveCurrent();
        Changed?.Invoke(Current, SelectionChangeReason.JobProgress);
    }

    private void StartJob(VideoConfig video) => _registry.Start(video.Source, _config.Format, _config.QualityMode,
        new AssetMetadata(video.title, video.author, video.duration));

    public void CancelDownloadForCurrent()
    {
        if (Current?.Source.AssetKey is { } key) _registry.Cancel(key, _config.Format);
    }

    private void ResolveCurrent()
    {
        if (Current is not { } video) return;
        video.Resolution = MediaResolver.Resolve(video, _config.Format, _library, _registry);
        CopyJobMirror(video);
    }

    private void CopyJobMirror(VideoConfig video)
    {
        video.DownloadProgress = 0;
        video.ConvertingProgress = null;
        video.DownloadState = video.Resolution.State == ResolveState.Present
            ? DownloadState.Downloaded : DownloadState.NotDownloaded;
        if (video.Resolution.State != ResolveState.Downloading || video.Source.AssetKey is not { } key ||
            !_registry.TryGetJob(key, _config.Format, out var job)) return;

        ApplyJobMirror(video, job);
    }

    private static void ApplyJobMirror(VideoConfig video, JobSnapshot job)
    {
        video.DownloadProgress = job.Progress;
        video.ConvertingProgress = job.ConvertingPercent;
        video.DownloadState = job.Phase switch
        {
            JobPhase.Preparing => DownloadState.Preparing,
            JobPhase.DownloadingVideo => DownloadState.DownloadingVideo,
            JobPhase.DownloadingAudio => DownloadState.DownloadingAudio,
            JobPhase.Converting => DownloadState.Converting,
            JobPhase.Cancelling => DownloadState.Cancelled,
            _ => DownloadState.Downloading
        };
    }

    private bool MatchesJob(string key, Format format) => Current?.Source.AssetKey == key && _config.Format == format;

    private void OnJobUpdated(string key, Format format)
    {
        if (!MatchesJob(key, format) || Current is not { Resolution.State: ResolveState.Downloading } video ||
            !_registry.TryGetJob(key, format, out var job)) return;
        ApplyJobMirror(video, job);
        Changed?.Invoke(Current, SelectionChangeReason.JobProgress);
    }

    private void OnJobEnded(string key, Format format, JobOutcome outcome)
    {
        if (!MatchesJob(key, format)) return;
        ResolveCurrent();
        Changed?.Invoke(Current, SelectionChangeReason.JobEnded);
    }

    private static bool SamePath(string? first, string? second) =>
        string.Equals(first, second, StringComparison.OrdinalIgnoreCase);
}
