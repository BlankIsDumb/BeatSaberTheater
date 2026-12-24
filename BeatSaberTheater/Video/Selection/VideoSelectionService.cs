using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BeatSaberTheater.Download;
using BeatSaberTheater.Library;
using BeatSaberTheater.Sync.Trim;
using BeatSaberTheater.Util;
using BeatSaberTheater.Video.Config;
using IPA.Utilities.Async;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SongCore;
using SongCore.Data;
using Zenject;
using Format = BeatSaberTheater.Settings.VideoFormats.Format;

namespace BeatSaberTheater.Video.Selection;

internal enum SelectionChangeReason { Selected, Rebuilt, FormatChanged, JobProgress, JobEnded, SearchSaved, Trashed, VideoDeleted, TurnedOff, TurnedOn, LibraryChosen, Trimmed, TrimRemoved }

internal sealed record TrimTicket(int Generation, string Level, string Identity, Format Format,
    ConfigKind Kind, string? Path, int Offset, float Speed, string? FileHash);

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
    internal const string ImportInProgressNote = "This video is being imported, so nothing was deleted.";
    internal const string LibraryUsageChangedNote = "The library changed, so nothing was deleted. Check again.";
    internal const string DeleteFailedNote = "Couldn't delete the video. See the log.";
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
    private (string Original, string Copy, VideoSource Source, Format Format)? _unselectedImportDelete;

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
    public BeatmapLevel? CurrentLevel { get; private set; }
    public VideoConfig? Current { get; private set; }
    public VideoConfig? TurnedOff { get; private set; }
    public bool IsTurnedOff => Current == null && TurnedOff != null;
    public int Generation { get; private set; }

    public void Initialize()
    {
        Events.DifficultySelected += SetDifficulty;
        SubscribeChangeChecks();
        _registry.JobUpdated += OnJobUpdated;
        _registry.JobEnded += OnJobEnded;
    }

    public void Dispose()
    {
        _disposed = true;
        FlushPendingSave();
        CancelPendingSave();
        Events.DifficultySelected -= SetDifficulty;
        UnsubscribeChangeChecks();
        _registry.JobUpdated -= OnJobUpdated;
        _registry.JobEnded -= OnJobEnded;
    }

    public void SelectLevel(BeatmapLevel? rawLevel) => SelectLevel(rawLevel, false);

    private void SelectLevel(BeatmapLevel? rawLevel, bool force)
    {
        FlushPendingSave();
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
        FlushPendingSave();
        _rawLevel = null;
        _playlistWrapper = null;
        _difficulty = null;
        _editorDir = originalPath;
        CurrentLevel = null;
        ResetSelection();
    }

    public void Reselect()
    {
        FlushPendingSave();
        if (_editorDir != null) SelectEditor(_editorDir);
        else SelectLevel(_rawLevel, true);
    }

    private void ResetSelection()
    {
        _writeRecords.Clear();
        _mapDir = null;
        _authoring = false;
        _primaryDir = _fallbackDir = _bindingDir = null;
        if (_config.TheaterActive)
        {
            _mapDir = _editorDir ?? (CurrentLevel == null ? null : _loader.GetMapPath(CurrentLevel));
            _authoring = _editorDir != null || VideoLoader.IsWipFolder(_mapDir);
            if (!_authoring && CurrentLevel is { } level)
            {
                _primaryDir = LibraryPaths.PrimaryBindingDir(level);
                _fallbackDir = LibraryPaths.FallbackBindingDir(level.levelID);
                _bindingDir = LibraryPaths.ChooseBindingDir(_primaryDir, _fallbackDir);
            }
        }

        Rebuild(SelectionChangeReason.Selected);
    }

    private void Rebuild(SelectionChangeReason reason, bool notify = true)
    {
        Generation++;
        // Before BuildEffective reads the files, so an edit that lands during the read is seen next time.
        TakeWatchedStamps();
        // BuildEffective can publish the off config only after the old Current has been cleared.
        Current = TurnedOff = null;
        if (_config.TheaterActive) Current = BuildEffective();
        ResolveCurrent();
        if (TurnedOff is { } off)
            _log.Info($"Video selection ({reason}): Off for this map ({off.Kind}, {off.Source.Kind})");
        else
            _log.Info($"Video selection ({reason}): {Current?.Kind ?? ConfigKind.None}, " +
                      $"{Current?.Source.Kind ?? VideoSourceKind.None}, {Current?.Resolution.State ?? ResolveState.None}");
        if (notify) Changed?.Invoke(Current, reason);
    }

    private VideoConfig? BuildEffective()
    {
        var layer = LayerReader.Read(_loader, _authoring, _mapDir, _bindingDir, CurrentLevel, _playlistWrapper, quiet: false);
        if (layer.Config is not { } copy) return null;
        var kind = layer.Kind;
        copy.Kind = kind;
        copy.SourceDir = layer.SourceDir;
        copy.BindingDir = _bindingDir;
        copy.ConfigFilePath = layer.ConfigFile;
        copy.IsWipLevel = _authoring;
        copy.LevelId = CurrentLevel?.levelID;
        copy.SelectionGeneration = Generation;
        if (kind == ConfigKind.Bundled) copy.bundledConfig = true;
        copy.Source = VideoSource.Parse(copy, layer.SourceDir, kind is ConfigKind.Mapper or ConfigKind.Authoring
            ? LocalBase.Map : LocalBase.Binding);

        TrimSpec.WarnInvalid(copy.trim, layer.ConfigFile ?? layer.SourceDir, _log);
        copy.trim = TrimSpec.EffectiveTrim(copy);
        copy.SourceHasTrim = copy.trim != null;
        if (copy.IsOverlayBacked)
        {
            copy.SourceBaselineOffset = copy.userSettings?.originalOffset ?? copy.offset;
            copy.SourceBaselineSpeed = copy.userSettings?.originalPlaybackSpeed ?? copy.PlaybackSpeed;
            if (ApplyOverlay(copy))
            {
                TurnedOff = copy;
                return null;
            }
        }

        ApplyDifficulty(copy);
        return copy;
    }

    private bool ApplyOverlay(VideoConfig copy)
    {
        var path = Path.Combine(_bindingDir!, VideoOverlay.FileName);
        var status = VideoOverlay.TryRead(path, out var overlay, _log);
        if (status == VideoOverlay.ReadStatus.Missing) return false;

        if (overlay?.Matches(copy) == true) return overlay.Apply(copy);

        _log.Info($"Ignored invalid video overlay: {path}");
        return false;
    }

    private const string UnreadableOverlayNote = "Couldn't read this map's video settings. See the log.";

    public bool TurnOffForMap(out string? error)
    {
        if (Current is not { IsOverlayBacked: true } video || video.Source.Identity is not { } identity ||
            _bindingDir == null)
            return Refuse("Off for this map", "This map has no video that can be turned off.", out error);
        if (ChangedOutside("Off for this map", out error)) return false;
        FlushPendingSave();

        try
        {
            var path = Path.Combine(_bindingDir, VideoOverlay.FileName);
            if (VideoOverlay.TryRead(path, out var overlay, _log) == VideoOverlay.ReadStatus.Failed)
                return Refuse("Off for this map", UnreadableOverlayNote, out error);

            if (overlay == null || overlay.offOnly || overlay.sourceIdentity != identity)
                overlay = new VideoOverlay { sourceIdentity = identity, offOnly = true };
            overlay.videoOff = true;
            WriteBinding(VideoOverlay.FileName, Serialize(overlay));

            _log.Info($"Off for this map: {video.LevelId}");
            Rebuild(SelectionChangeReason.TurnedOff);
            error = null;
            return true;
        }
        catch (Exception e)
        {
            _log.Error(e);
            return Refuse("Off for this map", e.Message, out error);
        }
    }

    public bool TurnOnForMap(out string? error)
    {
        if (Current != null || TurnedOff is not { } video || _bindingDir == null)
            return Refuse("Turn back on", "This map's video isn't turned off.", out error);
        if (ChangedOutside("Turn back on", out error)) return false;
        FlushPendingSave();
        if (IsLinkedBindingFolder(_bindingDir))
            return Refuse("Turn back on", $"Binding folder is a link, not written: {_bindingDir}", out error);

        try
        {
            var path = Path.Combine(_bindingDir, VideoOverlay.FileName);
            if (VideoOverlay.TryRead(path, out var overlay, _log) == VideoOverlay.ReadStatus.Failed)
                return Refuse("Turn back on", UnreadableOverlayNote, out error);
            if (overlay == null || overlay.sourceIdentity != video.Source.Identity)
            {
                Rebuild(SelectionChangeReason.Rebuilt);
                return Refuse("Turn back on", SelectionChangedNote, out error);
            }

            if (overlay.offOnly)
            {
                File.Delete(path);
                ForgetWrite(path);
            }
            else
            {
                overlay.videoOff = false;
                WriteBinding(VideoOverlay.FileName, Serialize(overlay));
            }

            // Removing the primary folder's last binding can expose the fallback binding.
            _bindingDir = LibraryPaths.ChooseBindingDir(_primaryDir!, _fallbackDir!);
            _log.Info($"Turn back on: {video.LevelId}");
            Rebuild(SelectionChangeReason.TurnedOn);
            error = null;
            return true;
        }
        catch (Exception e)
        {
            _log.Error(e);
            return Refuse("Turn back on", e.Message, out error);
        }
    }

    private bool Refuse(string action, string message, out string? error)
    {
        _log.Info($"Refused {action}: {message}");
        error = message;
        return false;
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
        FlushPendingSave();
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
        FlushPendingSave();
        Generation++;
        if (Current is { } video)
        {
            video.SelectionGeneration = Generation;
            video.ErrorMessage = null;
        }

        if (TurnedOff is { } off) off.SelectionGeneration = Generation;
        ResolveCurrent();
        Changed?.Invoke(Current, SelectionChangeReason.FormatChanged);
    }

    internal TrimTicket? CaptureTrimTicket(bool withFileHash)
    {
        // A save after the ticket would change the file and get the commit refused. Flush first: an outside edit found
        // here rebuilds the selection, and the ticket must describe the result.
        if (withFileHash) FlushPendingSave();
        if (_disposed || CurrentLevel == null || Current is not { Source.Identity: { } identity } video)
            return null;
        var path = video.IsOverlayBacked && _bindingDir != null
            ? Path.Combine(_bindingDir, VideoOverlay.FileName) : video.ConfigFilePath;
        string? hash = null;
        if (withFileHash && path != null)
        {
            try { hash = TrimFileHash(path); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                _log.Warn($"Couldn't read {path} for a trim action: {e.Message}");
                return null;
            }
        }
        return new TrimTicket(Generation, video.IsWipLevel ? _mapDir! : CurrentLevel.levelID, identity, _config.Format,
            video.Kind, path, video.offset, video.PlaybackSpeed, hash);
    }

    // The bytes the ticket was taken against. An outside rewrite not yet noticed still changes them.
    private static string? TrimFileHash(string path)
    {
        try { return AtomicFile.Sha256Hex(File.ReadAllBytes(path)); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    // No file I/O: the modal polls call this.
    internal bool TrimTicketMatches(TrimTicket ticket) =>
        CaptureTrimTicket(false) == ticket with { FileHash = null };

    internal bool ApplyTrim(TrimTicket t, TrimSpec spec, int offsetMs, out string? error) =>
        WriteTrim(t, spec, offsetMs, out error);

    internal bool RemoveTrim(TrimTicket t, out string? error) => WriteTrim(t, null, t.Offset, out error);

    private bool WriteTrim(TrimTicket ticket, TrimSpec? spec, int offset, out string? error)
    {
        if (!TrimTicketMatches(ticket) || Current is not { } video || ticket.Path == null)
            return Refuse("trim change", SelectionChangedNote, out error);
        try
        {
            if (TrimFileHash(ticket.Path) != ticket.FileHash) return Refuse("trim change", SelectionChangedNote, out error);
            var json = ReadWipConfig(ticket.Path);
            if (json == null && !video.IsOverlayBacked) return Refuse("trim change", SelectionChangedNote, out error);
            if (video.IsOverlayBacked && (json == null ||
                !string.Equals((string?)Property(json, "sourceIdentity")?.Value, ticket.Identity, StringComparison.Ordinal)))
                json = new JObject();
            json ??= new JObject();
            SetProperty(json, "trim", spec);
            if (video.IsOverlayBacked)
            {
                SetProperty(json, "sourceIdentity", ticket.Identity);
                SetProperty(json, "trimCleared", spec == null && video.SourceHasTrim ? true : (bool?)null);
                if (spec != null || video.SourceHasTrim && (bool?)Property(json, "offOnly")?.Value != false)
                {
                    SetProperty(json, "offset", offset);
                    SetProperty(json, "playbackSpeed", ticket.Speed);
                    SetProperty(json, "customOffset", spec != null || video.userSettings?.customOffset == true);
                    SetProperty(json, "offOnly", false);
                }
                WriteBinding(VideoOverlay.FileName, Serialize(json));
            }
            else
            {
                if (spec != null)
                {
                    if (offset != ticket.Offset)
                    {
                        var settings = Property(json, "userSettings")?.Value as JObject ?? new JObject();
                        var baseline = OriginalSync(video);
                        if (Property(settings, "originalOffset")?.Value is null or { Type: JTokenType.Null })
                            SetProperty(settings, "originalOffset", baseline.Offset);
                        if (Property(settings, "originalPlaybackSpeed")?.Value is null or { Type: JTokenType.Null })
                            SetProperty(settings, "originalPlaybackSpeed", baseline.Speed);
                        SetProperty(json, "userSettings", settings);
                    }
                    SetProperty(json, "offset", offset);
                }
                if (video.Kind == ConfigKind.Authoring) WriteTracked(ticket.Path, Serialize(json));
                else WriteBinding(Path.GetFileName(ticket.Path), Serialize(json));
            }
        }
        catch (Exception e)
        {
            _log.Error(e);
            return Refuse("trim change", "Couldn't save this map's trim. See the log.", out error);
        }

        // The atomic write is the commit. A refresh failure must not turn it into a reported write failure.
        _library.BumpUsageRevision();
        error = null;
        try { Rebuild(spec == null ? SelectionChangeReason.TrimRemoved : SelectionChangeReason.Trimmed); }
        catch (Exception e)
        {
            error = "Trim saved, but Theater couldn't refresh this map. See the log.";
            _log.Error(e);
        }
        return true;
    }

    internal void RefreshTrimRepair(string key)
    {
        FlushPendingSave();
        if (TrimSpec.EffectiveAssetKey(Current) == key) Rebuild(SelectionChangeReason.Trimmed);
    }

    internal void RecordOriginalSync(VideoConfig video)
    {
        if (video.Kind is not (ConfigKind.User or ConfigKind.Authoring)) return;
        var baseline = OriginalSync(video);
        video.userSettings ??= new UserSettings();
        video.userSettings.originalOffset ??= baseline.Offset;
        video.userSettings.originalPlaybackSpeed ??= baseline.Speed;
    }

    private (int Offset, float Speed) OriginalSync(VideoConfig video) =>
        (video.userSettings?.originalOffset ??
            (video.bundledConfig == true && CurrentLevel != null ? _loader.GetBundledConfigOffset(CurrentLevel) : null)
            ?? video.offset, video.userSettings?.originalPlaybackSpeed ?? video.PlaybackSpeed);

    private static JProperty? Property(JObject json, string name) =>
        json.Property(name, StringComparison.OrdinalIgnoreCase);

    private static void SetProperty(JObject json, string name, object? value)
    {
        foreach (var property in json.Properties().Where(p =>
                     string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)).ToArray())
            property.Remove();
        if (value != null) json[name] = JToken.FromObject(value);
    }

    public bool SaveSync(out string? error)
    {
        CancelPendingSave();
        return SaveSyncNow(out error);
    }

    private bool SaveSyncNow(out string? error)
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
                    customOffset = video.userSettings?.customOffset == true,
                    trim = video.OverlayTrimMode == OverlayTrimMode.Replace ? TrimSpec.EffectiveTrim(video) : null,
                    trimCleared = video.OverlayTrimMode == OverlayTrimMode.Clear
                };
                WriteBinding(VideoOverlay.FileName, Serialize(overlay));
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

    public bool SaveSearchChoice(YTResult result, out string? error) =>
        SaveChoice(new VideoConfig(result), SelectionChangeReason.SearchSaved, out error);

    public bool SaveLibraryChoice(LibraryAsset asset, out string? error)
    {
        var chosen = new VideoConfig
        {
            videoID = asset.Source.YouTubeId,
            videoUrl = asset.Source.Kind == VideoSourceKind.Url ? asset.Source.DownloadUrl : null,
            title = asset.Title,
            author = asset.Author,
            duration = asset.Duration ?? 0,
            offset = asset.Trim == null ? 0 : (int)asset.Trim.Spec.Keep[0].StartMs,
            trim = asset.Trim?.Spec,
            playbackSpeed = 1f
        };
        if (VideoSource.Parse(chosen, null, LocalBase.Binding).AssetKey != (asset.Trim?.Parent ?? asset.Key))
        {
            _log.Warn($"Library choice source mismatch: {asset.Key}");
            return Refuse("library choice", "This library folder doesn't match its video. See the log.", out error);
        }

        return SaveChoice(chosen, SelectionChangeReason.LibraryChosen, out error);
    }

    private bool SaveChoice(VideoConfig chosen, SelectionChangeReason reason, out string? error)
    {
        FlushPendingSave();
        chosen.Source = VideoSource.Parse(chosen, null, LocalBase.Binding);
        var key = TrimSpec.EffectiveAssetKey(chosen);
        if (key != null && TrimSpec.EffectiveAssetKey(Current) == key)
            return Refuse("video choice", "This map already uses this video.", out error);
        if (key != null && _registry.IsDeleteReserved(key))
            return Refuse("video choice", "This video is being deleted or imported.", out error);
        if (!_config.TheaterActive || (_authoring ? _mapDir == null : _bindingDir == null))
            return Refuse("video choice", "No map or editor folder is selected.", out error);
        if (!_authoring && key != null && TrimSpec.EffectiveTrim(chosen) == null &&
            (Current is { Kind: ConfigKind.User } || IsTurnedOff || TrimSpec.EffectiveTrim(Current) != null))
        {
            var own = OwnLayerSource(out var ownTrim);
            if (own?.AssetKey == key && own.Identity is { } identity)
                return ReturnToOwnVideo(identity, ownTrim, reason, out error);
        }

        try
        {
            if (_authoring)
            {
                chosen.configByMapper = true;
                if (_editorDir != null)
                {
                    WriteTracked(VideoLoader.GetConfigPath(_mapDir!), Serialize(chosen));
                }
                else
                {
                    string path;
                    JObject? original;
                    try
                    {
                        path = VideoLoader.GetConfigPath(_mapDir!, strict: true);
                        original = ReadWipConfig(path);
                    }
                    catch (Exception e)
                    {
                        _log.Error(e);
                        return Refuse("video choice", "Couldn't read this WIP map's video config. Fix or delete it first.",
                            out error);
                    }

                    WriteTracked(path, Serialize(original == null ? chosen : ReplaceWipVideo(original, chosen)));
                }
            }
            else
            {
                WriteBinding(dir => VideoLoader.GetConfigPath(dir, strict: true), Serialize(chosen));
            }
        }
        catch (Exception e)
        {
            _log.Error(e);
            return Refuse("video choice", "Couldn't save your video choice. See the log.", out error);
        }

        Rebuild(reason, false);
        if (Current?.Resolution is { State: ResolveState.Missing, IsTrimmed: false })
        {
            StartJob(Current);
            ResolveCurrent();
        }

        Changed?.Invoke(Current, reason);
        if (!_authoring && CurrentLevel is { } level) VideoLoader.SetIndexed(level.levelID, true);
        if (reason == SelectionChangeReason.LibraryChosen) _log.Info($"Library choice for {CurrentLevel?.levelID}: {key}");
        error = null;
        return true;
    }

    // The map's own video as Trash would reveal it: mapper, then playlist, then bundled.
    private VideoSource? OwnLayerSource(out bool hasTrim)
    {
        hasTrim = false;
        var own = LayerReader.Read(_loader, false, _mapDir, _bindingDir, CurrentLevel, _playlistWrapper, quiet: true,
            skipUserLayer: true);
        if (own.Config is not { } config) return null;
        hasTrim = TrimSpec.EffectiveTrim(config) != null;
        return VideoSource.Parse(config, own.SourceDir, own.Kind == ConfigKind.Mapper ? LocalBase.Map : LocalBase.Binding);
    }

    // Choosing the map's own video goes back to it instead of saving a new choice at 0 ms, so the overlay's sync
    // override (or the source's own sync) keeps applying, along with later mapper sync updates. Equivalent to Trash
    // plus Turn back on.
    private bool ReturnToOwnVideo(string identity, bool ownTrim, SelectionChangeReason reason, out string? error)
    {
        const string failedNote = "Couldn't save your video choice. See the log.";
        if (ChangedOutside("video choice", out error)) return false;
        FlushPendingSave();
        if (IsLinkedBindingFolder(_bindingDir!))
            return Refuse("video choice", $"Binding folder is a link, not written: {_bindingDir}", out error);

        var failures = new List<string>();
        try
        {
            var path = Path.Combine(_bindingDir!, VideoOverlay.FileName);
            if (VideoOverlay.TryRead(path, out var overlay, _log) == VideoOverlay.ReadStatus.Failed)
                return Refuse("video choice", UnreadableOverlayNote, out error);

            var ownCurrent = Current is { IsOverlayBacked: true } ? Current : TurnedOff;
            if (ownTrim || overlay is { offOnly: false, trim: { IsValid: true } } && overlay.sourceIdentity == identity)
            {
                var same = overlay?.sourceIdentity == identity;
                var json = same ? ReadWipConfig(path) ?? new JObject() : new JObject();
                SetProperty(json, "sourceIdentity", identity);
                SetProperty(json, "trim", null);
                SetProperty(json, "trimCleared", ownTrim ? true : (bool?)null);
                SetProperty(json, "videoOff", false);
                if (!same || overlay!.offOnly)
                {
                    var own = LayerReader.Read(_loader, false, _mapDir, _bindingDir, CurrentLevel, _playlistWrapper,
                        quiet: true, skipUserLayer: true).Config;
                    SetProperty(json, "offset", ownCurrent?.offset ?? own?.offset ?? 0);
                    SetProperty(json, "playbackSpeed", ownCurrent?.PlaybackSpeed ?? own?.PlaybackSpeed ?? 1f);
                    SetProperty(json, "customOffset", ownCurrent?.userSettings?.customOffset == true);
                }
                SetProperty(json, "offOnly", false);
                WriteBinding(VideoOverlay.FileName, Serialize(json));
            }
            // Clear the off switch first: the overlay keeps its folder from being removed with the user config.
            else if (overlay is { videoOff: true } && overlay.sourceIdentity == identity)
            {
                if (overlay.offOnly)
                {
                    File.Delete(path);
                    ForgetWrite(path);
                }
                else
                {
                    overlay.videoOff = false;
                    WriteBinding(VideoOverlay.FileName, Serialize(overlay));
                }
            }

            if (Current is { Kind: ConfigKind.User } user) DeleteUserConfigs(user, failures);
        }
        catch (Exception e)
        {
            _log.Error(e);
            return Refuse("video choice", failedNote, out error);
        }

        // Removing the primary folder's last binding can expose the fallback binding.
        _bindingDir = LibraryPaths.ChooseBindingDir(_primaryDir!, _fallbackDir!);
        if (CurrentLevel is { } level) VideoLoader.SetIndexed(level.levelID, true);
        _log.Info($"Video choice for {CurrentLevel?.levelID} is the map's own video ({identity}); returning to it " +
                  $"({failures.Count} failures)");
        Rebuild(reason, false);
        if (Current?.Resolution is { State: ResolveState.Missing, IsTrimmed: false })
        {
            StartJob(Current);
            ResolveCurrent();
        }

        Changed?.Invoke(Current, reason);
        error = failures.Count == 0 ? null : failedNote;
        return failures.Count == 0;
    }

    private static JObject? ReadWipConfig(string path)
    {
        try
        {
            var text = File.ReadAllText(path);
            return JsonConvert.DeserializeObject<JObject>(text,
                new JsonSerializerSettings { DateParseHandling = DateParseHandling.None })
                ?? throw new JsonException("The WIP config is empty.");
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static JObject ReplaceWipVideo(JObject original, VideoConfig chosen)
    {
        // Replace only video and sync settings. Keep authored scene fields and extensions we don't deserialize.
        Set("videoID", chosen.videoID);
        Set("videoUrl", chosen.videoUrl);
        Set("title", chosen.title);
        Set("author", chosen.author);
        Set("duration", chosen.duration);
        Set("offset", chosen.offset);
        Set("trim", chosen.trim);
        Set("playbackSpeed", 1f);
        Set("configByMapper", true);
        foreach (var property in new[] { "videoFile", "downloadedFormats", "endVideoAt", "loop", "userSettings" })
            Set(property, null);
        return original;

        void Set(string name, object? value)
        {
            // Newtonsoft's config reader is case-insensitive, including for old hand-edited properties.
            foreach (var property in original.Properties().Where(p =>
                         string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)).ToArray())
                property.Remove();
            if (value != null) original[name] = JToken.FromObject(value);
        }
    }

    private static string Serialize(object value) => JsonConvert.SerializeObject(value, Formatting.Indented);

    private string WriteBinding(string filename, string text) =>
        WriteBinding(dir => Path.Combine(dir, filename), text);

    private string WriteBinding(Func<string, string> pathForFolder, string text)
    {
        var dir = _bindingDir!;
        try
        {
            var primaryPath = pathForFolder(dir);
            WriteBindingPath(dir, primaryPath, text);
            return primaryPath;
        }
        catch (PathTooLongException) when (_fallbackDir != null && !SamePath(dir, _fallbackDir))
        {
            dir = _fallbackDir;
            var path = pathForFolder(dir);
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

        if (ChangedOutside("Trash", out error)) return false;
        FlushPendingSave();

        var failures = new List<string>();
        DeleteUserConfigs(video, failures);

        VideoLoader.SetIndexed(level.levelID,
            new[] { _primaryDir!, _fallbackDir! }.Any(dir => File.Exists(VideoLoader.GetConfigPath(dir))));
        _log.Info($"Trash for {level.levelID} ({failures.Count} failures)");
        Rebuild(SelectionChangeReason.Trashed);
        if (failures.Count == 0) return true;
        error = string.Join(System.Environment.NewLine, failures);
        return false;
    }

    // Removes this map's own choice (both binding folders, both config names) and any binding folder left empty.
    // Overlays and media are never touched.
    private void DeleteUserConfigs(VideoConfig video, List<string> failures)
    {
        var folders = new[] { _primaryDir!, _fallbackDir! };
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
                ForgetWrite(path);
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

        if (ChangedOutside("WIP Trash", out error)) return false;
        FlushPendingSave();

        var failures = new List<string>();
        foreach (var name in new[] { VideoLoader.LEGACY_CONFIG_FILENAME, VideoLoader.CONFIG_FILENAME })
        {
            var path = Path.Combine(_mapDir, name);
            try
            {
                if (!File.Exists(path)) continue;
                File.Delete(path);
                ForgetWrite(path);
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
        Current?.Resolution is { State: ResolveState.Present, Owner: MediaOwner.TheaterLegacy } resolution
            ? new DeleteVideoTicket(Generation, Current.LevelId, resolution)
            : null;

    public bool ConfirmDeleteVideo(DeleteVideoTicket ticket, out string? note)
    {
        if (ticket.Owner != MediaOwner.TheaterLegacy)
        {
            _log.Info("Refused Delete Video because the ticket isn't for a legacy per-map file.");
            note = SelectionChangedNote;
            return false;
        }

        if (StampsChanged())
        {
            _log.Info("Refused Delete Video because the config changed outside the game.");
            HandleExternalChange(CancelPendingSave());
            note = SelectionChangedNote;
            return false;
        }

        FlushPendingSave();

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

        if (LibraryMutationGate.Trimming)
        {
            note = LibraryMutationGate.TrimmingNote;
            _log.Info($"Refused Delete Video for {ticket.Path}. {note}");
            return false;
        }

        if (_registry.IsImportPath(ticket.Path) ||
            (video.Source.AssetKey is { } key && _registry.IsDeleteReserved(key)) || LibraryMutationGate.Importing)
        {
            _log.Info($"Refused Delete Video for {ticket.Path}. {ImportInProgressNote}");
            note = ImportInProgressNote;
            return false;
        }

        note = null;
        BeforeVideoDelete?.Invoke();
        _log.Info($"Delete Video ({ticket.Owner}): {ticket.Path}");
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

    internal ISet<string> GetLibraryProtectedKeys()
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        if (TrimSpec.EffectiveAssetKey(Current) is { } sourceKey) keys.Add(sourceKey);
        if (AssetLibrary.KeyFromMediaPath(Current?.ResolvedPath) is { } pathKey) keys.Add(pathKey);
        // Any running or queued download is covered by the registry's busy check, even after changing maps.
        return keys;
    }

    internal void RetirePlaybackForImport()
    {
        try { BeforeVideoDelete?.Invoke(); }
        catch (Exception e) { _log.Error(e); }
    }

    internal void RefreshAfterImport()
    {
        if (_disposed) return;
        FlushPendingSave();
        Rebuild(SelectionChangeReason.VideoDeleted);
    }

    internal void DeleteLibraryAssets(IReadOnlyList<string> keys, bool requireUnused, ISet<string>? unusedKeys,
        int usageRevision, Action<int, IReadOnlyList<string>> done)
    {
        FlushPendingSave();
        const LibraryMutationGate.Kind deletion = LibraryMutationGate.Kind.LibraryDelete;
        if (!LibraryMutationGate.TryEnter(deletion))
        {
            RefuseAll(LibraryMutationGate.Trimming ? LibraryMutationGate.TrimmingNote :
                "An import is running. Try again after it finishes.");
            return;
        }

        var admitted = new List<string>();
        var failures = new List<string>();
        var outcomes = new List<(DeleteOutcome Outcome, string? Error)>();
        var workerStarted = false;

        try
        {
            if (usageRevision != _library.UsageRevision)
            {
                RefuseAll(LibraryUsageChangedNote);
                return;
            }

            var protectedKeys = requireUnused ? GetLibraryProtectedKeys() : null;
            foreach (var key in keys)
            {
                string? failure = null;
                if (!_registry.TryReserveDelete(key))
                    failure = "A download or import for this video is running. Try again after it finishes.";
                else if (requireUnused && (unusedKeys?.Contains(key) != true || protectedKeys!.Contains(key)))
                {
                    failure = "This video is no longer unused.";
                    _registry.ReleaseDelete(key);
                }
                else
                    admitted.Add(key);

                if (failure == null) continue;
                failures.Add(failure);
                _log.Info($"Library delete {key}: refused. {failure}");
            }

            if (admitted.Count == 0)
            {
                done(0, failures);
                return;
            }

            RetirePlaybackForImport();
            // A confirmed delete outlives the view and owns the gate through Complete, even across a menu restart.
            Task worker;
            try { worker = Task.Run(DeleteOnWorker, CancellationToken.None); }
            catch (Exception e)
            {
                _log.Error(e);
                Complete();
                admitted.Clear();
                return;
            }
            workerStarted = true;
            worker.LogErrors(_log, "Deleting library assets");

            async Task DeleteOnWorker()
            {
                try
                {
                    foreach (var key in admitted)
                    {
                        try
                        {
                            var outcome = _library.DeleteAsset(key, out var error);
                            outcomes.Add((outcome, error));
                        }
                        catch (Exception e)
                        {
                            _log.Error(e);
                            outcomes.Add((DeleteOutcome.Refused, e.Message));
                        }
                    }
                }
                finally
                {
                    try { await UnityMainThreadTaskScheduler.Factory.StartNew(Complete).ConfigureAwait(false); }
                    finally { LibraryMutationGate.Exit(deletion); }
                }
            }
        }
        finally
        {
            if (!workerStarted)
            {
                foreach (var key in admitted) _registry.ReleaseDelete(key);
                LibraryMutationGate.Exit(deletion);
            }
        }

        void RefuseAll(string reason)
        {
            foreach (var key in keys) _log.Info($"Library delete {key}: refused. {reason}");
            done(0, keys.Select(_ => reason).ToArray());
        }

        void Complete()
        {
            foreach (var key in admitted) _registry.ReleaseDelete(key);
            if (_disposed) return;

            var deleted = 0;
            try
            {
                for (var i = 0; i < admitted.Count; i++)
                {
                    var (outcome, error) = i < outcomes.Count
                        ? outcomes[i]
                        : (DeleteOutcome.Refused, DeleteFailedNote);
                    _log.Info($"Library delete {admitted[i]}: {outcome.ToString().ToLowerInvariant()}" +
                              (error == null ? "" : $". {error}"));
                    if (outcome == DeleteOutcome.Deleted) deleted++;
                    if (outcome is DeleteOutcome.Partial or DeleteOutcome.Refused)
                        failures.Add(error ?? DeleteFailedNote);
                }

                // The player was retired even for a delete unrelated to the current selection.
                Rebuild(SelectionChangeReason.VideoDeleted);
            }
            finally
            {
                done(deleted, failures);
            }
        }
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

    internal void StartParentDownload()
    {
        if (Current is not { Source.AssetKey: not null } video) return;
        _registry.Start(video.Source, Format.Mp4, _config.QualityMode,
            new AssetMetadata(video.title, video.author, video.duration));
        ResolveCurrent();
        Changed?.Invoke(Current, SelectionChangeReason.JobProgress);
    }

    public void CancelDownloadForCurrent()
    {
        if (Current?.Source.AssetKey is { } key) _registry.Cancel(key, _config.Format);
    }

    // A map can be selected just after the main thread hands its unselected file to the worker for deletion.
    // During that handoff, bind a matching new selection to the already verified copy so it cannot cache the old path.
    internal void BeginUnselectedImportDelete(string original, string copy, VideoSource source, Format format) =>
        _unselectedImportDelete = (original, copy, source, format);

    internal void EndUnselectedImportDelete() => _unselectedImportDelete = null;

    internal static bool IsSameImportPath(string? path, string canonicalPath)
    {
        if (path == null) return false;
        return SamePath(Path.GetFullPath(path), canonicalPath);
    }

    private void ResolveCurrent()
    {
        if (Current is not { } video) return;
        video.Resolution = MediaResolver.Resolve(video, _config.Format, _library, _registry);
        if (_unselectedImportDelete is { } handoff && handoff.Format == _config.Format &&
            video.Source.AssetKey == handoff.Source.AssetKey && video.Source.Kind == handoff.Source.Kind &&
            video.Source.YouTubeId == handoff.Source.YouTubeId && video.Source.DownloadUrl == handoff.Source.DownloadUrl &&
            IsSameImportPath(video.ResolvedPath, handoff.Original))
            video.Resolution = new Resolution(ResolveState.Present, handoff.Format, handoff.Copy, MediaOwner.Library);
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
