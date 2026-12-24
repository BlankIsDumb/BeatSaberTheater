using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using BeatmapEditor3D.DataModels;
using BeatSaberMarkupLanguage;
using BeatSaberMarkupLanguage.Attributes;
using BeatSaberMarkupLanguage.Components;
using BeatSaberMarkupLanguage.GameplaySetup;
using BeatSaberMarkupLanguage.Parser;
using BeatSaberTheater.Download;
using BeatSaberTheater.Library;
using BeatSaberTheater.Playback;
using BeatSaberTheater.Services;
using BeatSaberTheater.Settings;
using BeatSaberTheater.Sync;
using BeatSaberTheater.Util;
using BeatSaberTheater.Video;
using BeatSaberTheater.Video.Config;
using BeatSaberTheater.Video.Selection;
using HMUI;
using IPA.Utilities.Async;
using JetBrains.Annotations;
using SongCore.Data;
using TMPro;
using UnityEngine;
using UnityEngine.Networking;
using UnityEngine.UI;
using Zenject;
using Object = UnityEngine.Object;

namespace BeatSaberTheater.VideoMenu;

public partial class VideoMenuUI : IInitializable, IDisposable
{
    // The blue the menu already uses for the offset being tried in the Auto sync popup (#00BEFF)
    private static readonly Color OwnVideoBlue = new(0f, 190f / 255f, 1f);

    private const float MinPlaybackSpeed = 0.25f;
    private const float MaxPlaybackSpeed = 2f;

    private readonly GameplaySetup _gameplaySetup;
    private readonly LoggingService _loggingService;
    private readonly PlaybackManager _playbackManager;
    private readonly PluginConfig _config;

    [UIObject("root-object")] private readonly GameObject _root = null!;
    [UIComponent("no-video-bg")] private readonly RectTransform _noVideoViewRect = null!;
    [UIComponent("video-details")] private readonly RectTransform _videoDetailsViewRect = null!;
    [UIComponent("video-search-results")] private readonly RectTransform _videoSearchResultsViewRect = null!;
    [UIComponent("video-list")] private readonly CustomListTableData _customListTableData = null!;

    [UIComponent("search-results-loading")]
    private readonly TextMeshProUGUI _searchResultsLoadingText = null!;

    [UIComponent("search-keyboard")] private readonly ModalKeyboard _searchKeyboard = null!;
    [UIComponent("video-title")] private readonly TextMeshProUGUI _videoTitleText = null!;
    [UIComponent("no-video-text")] private readonly TextMeshProUGUI _noVideoText = null!;
    [UIComponent("video-author")] private readonly TextMeshProUGUI _videoAuthorText = null!;
    [UIComponent("video-duration")] private readonly TextMeshProUGUI _videoDurationText = null!;
    [UIComponent("video-status")] private readonly TextMeshProUGUI _videoStatusText = null!;
    [UIComponent("video-offset-label")] private readonly TextMeshProUGUI _videoOffsetLabel = null!;
    [UIComponent("video-offset")] private readonly TextMeshProUGUI _videoOffsetText = null!;
    [UIComponent("video-thumbnail")] private readonly Image _videoThumnnail = null!;
    [UIComponent("preview-button")] private readonly TextMeshProUGUI _previewButtonText = null!;
    [UIComponent("preview-button")] private readonly Button _previewButton = null!;
    [UIComponent("search-button")] private readonly Button _searchButton = null!;
    [UIComponent("library-open-button")] private readonly Button _libraryOpenButton = null!;
    [UIComponent("library-button")] private readonly Button _libraryButton = null!;
    [UIComponent("video-off-button")] private readonly Button _videoOffButton = null!;
    [UIComponent("map-video-on-button")] private readonly Button _mapVideoOnButton = null!;
    [UIComponent("delete-video-text")] private readonly TextMeshProUGUI _deleteVideoText = null!;
    [UIComponent("delete-config-button")] private readonly Button _deleteButton = null!;
    [UIComponent("delete-video-button")] private readonly Button _deleteVideoButton = null!;
    [UIComponent("delete-video-button")] private readonly TextMeshProUGUI _deleteVideoButtonText = null!;
    [UIComponent("download-button")] private readonly Button _downloadButton = null!;
    [UIComponent("revert-offset-button")] private readonly Button _revertOffsetButton = null!;
    [UIObject("title-buttons")] private readonly GameObject _titleButtons = null!;
    [UIComponent("display-settings-view")] private readonly RectTransform _displaySettingsViewRect = null!;
    [UIComponent("turn-on-button")] private readonly Button _turnOnButton = null!;
    [UIObject("offset-controls")] private readonly GameObject _offsetControls = null!;
    [UIObject("customize-offset-toggle")] private readonly GameObject _customizeOffsetToggle = null!;
    [UIComponent("auto-sync-button")] private readonly Button _autoSyncButton = null!;
    [UIComponent("auto-sync-button")] private readonly TextMeshProUGUI _autoSyncButtonText = null!;
    [UIComponent("auto-sync-modal")] private readonly ModalView _autoSyncModal = null!;
    [UIComponent("auto-sync-title")] private readonly TextMeshProUGUI _autoSyncTitle = null!;
    [UIComponent("auto-sync-subtitle")] private readonly TextMeshProUGUI _autoSyncSubtitle = null!;
    [UIObject("auto-sync-rows")] private readonly GameObject _autoSyncRows = null!;

    [UIObject("auto-sync-row-0")] private readonly GameObject _autoSyncRow0 = null!;
    [UIComponent("auto-sync-offset-0")] private readonly TextMeshProUGUI _autoSyncOffset0 = null!;
    [UIComponent("auto-sync-tag-0")] private readonly TextMeshProUGUI _autoSyncTag0 = null!;
    [UIComponent("auto-sync-info-0")] private readonly TextMeshProUGUI _autoSyncInfo0 = null!;
    [UIComponent("auto-sync-try-0")] private readonly Button _autoSyncTry0 = null!;
    [UIComponent("auto-sync-try-0")] private readonly TextMeshProUGUI _autoSyncTryText0 = null!;
    [UIComponent("auto-sync-apply-0")] private readonly Button _autoSyncApply0 = null!;
    [UIComponent("auto-sync-note-0")] private readonly TextMeshProUGUI _autoSyncNote = null!;

    [UIObject("auto-sync-row-1")] private readonly GameObject _autoSyncRow1 = null!;
    [UIComponent("auto-sync-offset-1")] private readonly TextMeshProUGUI _autoSyncOffset1 = null!;
    [UIComponent("auto-sync-tag-1")] private readonly TextMeshProUGUI _autoSyncTag1 = null!;
    [UIComponent("auto-sync-info-1")] private readonly TextMeshProUGUI _autoSyncInfo1 = null!;
    [UIComponent("auto-sync-try-1")] private readonly Button _autoSyncTry1 = null!;
    [UIComponent("auto-sync-try-1")] private readonly TextMeshProUGUI _autoSyncTryText1 = null!;
    [UIComponent("auto-sync-apply-1")] private readonly Button _autoSyncApply1 = null!;

    [UIObject("auto-sync-row-2")] private readonly GameObject _autoSyncRow2 = null!;
    [UIComponent("auto-sync-offset-2")] private readonly TextMeshProUGUI _autoSyncOffset2 = null!;
    [UIComponent("auto-sync-tag-2")] private readonly TextMeshProUGUI _autoSyncTag2 = null!;
    [UIComponent("auto-sync-info-2")] private readonly TextMeshProUGUI _autoSyncInfo2 = null!;
    [UIComponent("auto-sync-try-2")] private readonly Button _autoSyncTry2 = null!;
    [UIComponent("auto-sync-try-2")] private readonly TextMeshProUGUI _autoSyncTryText2 = null!;
    [UIComponent("auto-sync-apply-2")] private readonly Button _autoSyncApply2 = null!;

    [UIParams] private readonly BSMLParserParams _bsmlParserParams = null!;

    private Coroutine? _searchLoadingCoroutine;
    private Coroutine? _updateSearchResultsCoroutine;

    [UIValue("customize-offset")]
    public bool CustomizeOffset
    {
        get => _currentVideo != null &&
               ((!_currentVideo.IsOfficialConfig && _currentVideo.Kind != ConfigKind.Mapper) ||
                _currentVideo.userSettings?.customOffset == true);
        set
        {
            if (_currentVideo == null || !value) return;

            _currentVideo.userSettings ??= new UserSettings();
            _currentVideo.userSettings.customOffset = true;
            RecordOriginalSync(_currentVideo);
            SaveSync();
            _customizeOffsetToggle.SetActive(false);
            _offsetControls.SetActive(true);
            UpdateRevertOffsetButton();
            UpdateAutoSyncButton();
        }
    }

    [UIValue("playback-speed")]
    public float PlaybackSpeed
    {
        get => ClampSpeed(_currentVideo?.PlaybackSpeed ?? 1f);
        set
        {
            if (_currentVideo == null) return;

            var speed = ClampSpeed(value);
            // A slider refresh can echo its displayed value, even if a config's speed is outside the slider range.
            if (Mathf.Approximately(speed, ClampSpeed(_currentVideo.PlaybackSpeed))) return;

            RecordOriginalSync(_currentVideo);
            _currentVideo.playbackSpeed = speed;
            // A drag steps 0.01x at a time: save and log once it stops.
            _selectionService.RequestSaveSync(true);
            _playbackManager.ApplyPlaybackSpeed();
            UpdateOffsetControls();
        }
    }

    private static float ClampSpeed(float speed) =>
        Mathf.Clamp(Mathf.Round(speed * 100f) / 100f, MinPlaybackSpeed, MaxPlaybackSpeed);

    private VideoMenuStatus _menuStatus = null!;
    private LevelDetailViewController? _levelDetailMenu;
    private bool _videoMenuInitialized;

    private BeatmapLevel? _currentLevel;
    private SongData? _extraSongData;
    private SongData.DifficultyData? _difficultyData;
    private VideoConfig? _currentVideo;
    private bool _videoMenuActive;
    private int _selectedCell;
    private string _searchText = "";

    private string? _thumbnailURL;

    private bool _displaySettingsOpen;

    private (GameObject Row, TextMeshProUGUI Offset, TextMeshProUGUI Tag, TextMeshProUGUI Info, Button Try,
        TextMeshProUGUI TryText, Button Apply)[] _autoSyncRowControls = [];
    private CancellationTokenSource? _autoSyncCts;
    private VideoConfig? _autoSyncVideo;
    private bool _autoSyncPopupOpen;
    private int _autoSyncStartOffset;
    private int _autoSyncTriedIndex = -1;
    private readonly List<int> _autoSyncOffsets = [];
    private float? _autoSyncTryStart;
    private SyncConfidence _autoSyncConfidence;
    private bool _editorBeatmapSelected;

    private readonly TheaterCoroutineStarter _coroutineStarter;
    private readonly DisplaySettings _displaySettings;
    private readonly DownloadRegistry _registry;
    private readonly VideoSelectionService _selectionService;
    private readonly SearchService _searchService;
    private readonly VideoLoader _videoLoader;

    private readonly List<YTResult> _searchResults = [];
    private readonly List<YTResult> _rowResults = [];
    private int _searchGeneration;
    private bool _searchSaveFailed;
    private bool _searchOpen;
    private BeatmapLevel? _entitledSearchLevel;
    private DeleteVideoTicket? _deleteTicket;
    private HoverHint? _deleteVideoHint;
    private HoverHint? _deleteConfigHint;
    private int? _trashWipGeneration;
    private Image? _deleteVideoUnderline;

    internal VideoMenuUI(TheaterCoroutineStarter coroutineStarter, DisplaySettings displaySettings,
        DownloadRegistry registry, VideoSelectionService selectionService, GameplaySetup gameplaySetup, LoggingService loggingService,
        PlaybackManager playbackManager, PluginConfig config, SearchService searchService, VideoLoader videoLoader,
        AssetLibrary library, LibraryCatalog catalog)
    {
        _config = config;
        _coroutineStarter = coroutineStarter;
        _displaySettings = displaySettings;
        _registry = registry;
        _selectionService = selectionService;
        _gameplaySetup = gameplaySetup;
        _loggingService = loggingService;
        _playbackManager = playbackManager;
        _searchService = searchService;
        _videoLoader = videoLoader;
        _library = library;
        _catalog = catalog;
    }

    public void Initialize()
    {
        _loggingService.Debug("Adding tab");
        _gameplaySetup.AddTab("Theater", "BeatSaberTheater.VideoMenu.Views.video-menu.bsml", this);

        _loggingService.Debug("Initializing VideoMenu");
        Events.LevelSelected -= OnLevelSelected;
        Events.LevelSelected += OnLevelSelected;
        Events.DifficultySelected -= OnDifficultySelected;
        Events.DifficultySelected += OnDifficultySelected;

        if (_root == null)
        {
            _loggingService.Debug("RootObject is null!");
            return;
        }

        if (_levelDetailMenu != null) _levelDetailMenu.ButtonPressedAction -= OnDeleteVideoAction;

        _levelDetailMenu = new LevelDetailViewController();
        _levelDetailMenu.Initialize();
        _levelDetailMenu.ButtonPressedAction += OnDeleteVideoAction;
        CreateStatusListener();
        // Shrink the three title buttons as a group anchored at the right edge.
        // Scaling each button separately leaves half-empty slots between them.
        var titleButtons = (RectTransform)_titleButtons.transform;
        titleButtons.pivot = new Vector2(1f, 0.5f);
        titleButtons.localScale = new Vector3(0.5f, 0.5f, 1f);
        // BSML's text tag ignores preferred-width without a LayoutElement. Pin the title to 68 units so long
        // names can't push the 48-unit button group out of the row.
        var titleLayout = _videoTitleText.GetComponent<LayoutElement>();
        if (titleLayout == null) titleLayout = _videoTitleText.gameObject.AddComponent<LayoutElement>();
        titleLayout.minWidth = 68f;
        titleLayout.preferredWidth = 68f;
        titleLayout.flexibleWidth = 0f;

        _searchKeyboard.ClearOnOpen = false;
        _deleteVideoHint = _deleteVideoButton.GetComponent<HoverHint>();
        InitializeTrim();
        _deleteConfigHint = _deleteButton.GetComponent<HoverHint>();
        _deleteVideoUnderline = _deleteVideoButton.transform.Find("Underline")?.GetComponent<Image>();

        _autoSyncRowControls =
        [
            (_autoSyncRow0, _autoSyncOffset0, _autoSyncTag0, _autoSyncInfo0, _autoSyncTry0, _autoSyncTryText0, _autoSyncApply0),
            (_autoSyncRow1, _autoSyncOffset1, _autoSyncTag1, _autoSyncInfo1, _autoSyncTry1, _autoSyncTryText1, _autoSyncApply1),
            (_autoSyncRow2, _autoSyncOffset2, _autoSyncTag2, _autoSyncInfo2, _autoSyncTry2, _autoSyncTryText2, _autoSyncApply2)
        ];

        // BSML's text tag has no LayoutElement to receive preferred-width.
        SetAutoSyncTextWidth(_autoSyncSubtitle, 104f);
        foreach (var row in _autoSyncRowControls)
            SetAutoSyncTextWidth(row.Offset, 28f);

        if (_videoMenuInitialized) return;

        _videoMenuInitialized = true;
        _videoDetailsViewRect.gameObject.SetActive(false);
        _videoSearchResultsViewRect.gameObject.SetActive(false);

        _searchService.SearchProgress += SearchProgress;
        _searchService.SearchFinished += SearchFinished;
        _selectionService.Changed += OnSelectionChanged;
        _selectionService.DeferredSaveFailed += OnDeferredSaveFailed;
        _playbackManager.PlaybackError += SetupLevelDetailView;
        _selectionService.BeforeVideoDelete += RetireForVideoDelete;
        _displaySettings.TheaterEnabledChanged += OnTheaterEnabledChanged;

        if (!_registry.LibrariesAvailable())
            _loggingService.Warn(
                $"One or more of the libraries are missing. Downloading videos will not work. To fix this, reinstall Theater and make sure yt-dlp and ffmpeg are in the Theater Libs folder, which is located at {TheaterFileHelpers.TheaterLibsPath}.");
    }

    public void Dispose()
    {
        DisposeTrim();
        CloseLibrary();
        CancelAutoSync();
        _gameplaySetup.RemoveTab("Theater");
        _displaySettings.TheaterEnabledChanged -= OnTheaterEnabledChanged;
        _selectionService.Changed -= OnSelectionChanged;
        _selectionService.DeferredSaveFailed -= OnDeferredSaveFailed;
        _playbackManager.PlaybackError -= SetupLevelDetailView;
        _selectionService.BeforeVideoDelete -= RetireForVideoDelete;
        Events.LevelSelected -= OnLevelSelected;
        Events.DifficultySelected -= OnDifficultySelected;
        _searchService.SearchProgress -= SearchProgress;
        _searchService.SearchFinished -= SearchFinished;
        _searchService.StopSearch();
    }

    public void CreateStatusListener()
    {
        //This needs to be reinitialized every time a fresh menu scene load happens
        if (_menuStatus != null)
        {
            _menuStatus.DidEnable -= StatusViewerDidEnable;
            _menuStatus.DidDisable -= StatusViewerDidDisable;
            Object.Destroy(_menuStatus);
        }

        _menuStatus = _root.AddComponent<VideoMenuStatus>();
        _loggingService.Debug("Adding status listener to: " + _menuStatus.name);
        _menuStatus.DidEnable += StatusViewerDidEnable;
        _menuStatus.DidDisable += StatusViewerDidDisable;
    }

    public void ResetVideoMenu()
    {
        _bsmlParserParams.EmitEvent("hide-keyboard");
        _noVideoViewRect.gameObject.SetActive(true);
        _videoDetailsViewRect.gameObject.SetActive(false);
        SetButtonState(false);
        _turnOnButton.gameObject.SetActive(false);
        _mapVideoOnButton.gameObject.SetActive(false);

        // Checked before the libraries so there's always a way to turn Theater back on from here
        if (!_config.TheaterEnabled)
        {
            _noVideoText.text = "Theater is turned off.";
            _turnOnButton.gameObject.SetActive(true);
            return;
        }

        if (!_registry.LibrariesAvailable())
        {
            _noVideoText.text =
                "Libraries not found. Please reinstall Theater.\r\nMake sure you unzip the files from the Libs folder into 'Beat Saber\\Libs'.";
            return;
        }

        if (!_config.TheaterActive)
        {
            _noVideoText.text = "Theater is disabled in the mod list.";
            return;
        }

        if (_currentLevel == null)
        {
            _noVideoText.text = "No level selected";
            return;
        }

        if (_selectionService.TurnedOff is { } off && _selectionService.IsTurnedOff)
        {
            var title = TheaterFileHelpers.FilterEmoji(off.title ?? "Untitled Video");
            _noVideoText.text = "Video off for this map\r\n<size=80%>" + title + "</size>";
            _mapVideoOnButton.gameObject.SetActive(true);
        }
        else
        {
            _noVideoText.text = "No video configured";
        }
    }

    private bool SearchGate => _config.TheaterActive && _currentLevel != null &&
        !VideoLoader.IsDlcSong(_currentLevel) && _registry.LibrariesAvailable();

    private bool EnvironmentOnly => _currentVideo is { Source.Kind: VideoSourceKind.None,
        forceEnvironmentModifications: true };

    private bool SearchOrLibraryAllowed => !EnvironmentOnly && (SearchGate ||
        (_currentLevel != null && _entitledSearchLevel == _currentLevel &&
         _config.TheaterActive && _registry.LibrariesAvailable()));

    private void SetSearchAndLibraryButtons(bool gate)
    {
        Set(_searchButton);
        Set(_libraryOpenButton);
        Set(_libraryButton);

        void Set(Button button)
        {
            button.gameObject.SetActive(gate);
            button.interactable = gate;
        }
    }

    public void SetButtonState(bool state)
    {
        var trashable = _currentVideo?.Kind is ConfigKind.User or ConfigKind.Authoring;
        // Show or hide before changing interactable. BSML's icon only follows the button state while it's active and
        // doesn't re-sync on enable, so disabling a visible icon and re-enabling it while hidden left it dim.
        _deleteButton.gameObject.SetActive(trashable);
        _deleteButton.interactable = state && trashable;
        if (_deleteConfigHint != null)
            _deleteConfigHint.text = _currentVideo?.Kind == ConfigKind.Authoring
                ? "Delete this WIP map's video config file. The video file is kept."
                : "Remove this video from this map. The video file is kept.";
        var canTurnOff = _currentVideo is { IsOverlayBacked: true, Source.Identity: not null };
        _videoOffButton.gameObject.SetActive(canTurnOff);
        _videoOffButton.interactable = state && canTurnOff;
        SetSearchAndLibraryButtons(SearchOrLibraryAllowed);
        _previewButtonText.text = _playbackManager.IsPreviewPlaying ? "Stop preview" : "Preview";
        UpdateAutoSyncButton();
        UpdateMediaButtons(state);

        if (!EnvironmentOnly && _config.TheaterActive && _currentLevel != null &&
            VideoLoader.IsDlcSong(_currentLevel) && _registry.LibrariesAvailable())
            CheckEntitlementAndEnableSearch(_currentLevel).LogErrors(_loggingService, "Entitlement check");
    }

    private void UpdateMediaButtons(bool enabled)
    {
        var resolution = _currentVideo?.Resolution;
        var state = resolution?.State ?? ResolveState.None;
        var playableFile = state == ResolveState.Present;
        var managed = playableFile && resolution?.Owner == MediaOwner.TheaterLegacy;
        var downloading = state == ResolveState.Downloading;
        var canDownload = state == ResolveState.Missing && _registry.LibrariesAvailable();
        var trim = TrimSpec.EffectiveTrim(_currentVideo);
        var parentState = UpdateTrimButtons(enabled, trim);
        if (trim != null && state == ResolveState.Missing && parentState == AssetFolderState.Unverifiable)
            canDownload = false;

        _previewButton.interactable = enabled && playableFile;
        _deleteVideoButton.gameObject.SetActive(!playableFile || resolution?.Owner != MediaOwner.Library);
        _deleteVideoButton.interactable = enabled && (managed || canDownload ||
            (downloading && _currentVideo?.DownloadState != DownloadState.Cancelled));
        var label = playableFile ? "Delete Video" : downloading ? "Cancel" :
            trim != null && state == ResolveState.Missing
                ? parentState == AssetFolderState.Verified ? "Render trim" : "Download full video" : "Download";
        if (_deleteVideoButtonText.text != label) _deleteVideoButtonText.SetText(label);
        if (_deleteVideoUnderline != null)
            _deleteVideoUnderline.color = playableFile || downloading ? Color.grey
                : enabled && canDownload ? Color.green : Color.clear;

        if (_deleteVideoHint != null)
        {
            _deleteVideoHint.text = state switch
            {
                ResolveState.Present => managed ? "Delete this map's video file" : "Not managed by Theater yet",
                ResolveState.Downloading => "Cancel the download",
                ResolveState.Missing => trim == null ? "Download the video" :
                    parentState == AssetFolderState.Unverifiable ? TrimParentBlocked : label,
                _ => resolution?.Message ?? ""
            };
        }
    }

    private async Task CheckEntitlementAndEnableSearch(BeatmapLevel level)
    {
        var generation = _selectionService.Generation;
        var entitlement = await VideoLoader.GetEntitlementForLevel(level);
        await UnityMainThreadTaskScheduler.Factory.StartNew(() =>
        {
            if (entitlement != EntitlementStatus.Owned || _currentLevel != level ||
                _selectionService.Generation != generation || !_config.TheaterActive ||
                !_registry.LibrariesAvailable() || EnvironmentOnly || _searchButton == null) return;

            _entitledSearchLevel = level;
            SetSearchAndLibraryButtons(true);
        });
    }

    public void SetupVideoDetails()
    {
        if (!_videoSearchResultsViewRect)
        {
            _loggingService.Warn("Video search results view rect is null, skipping UI setup");
            return;
        }

        // The Display view stays up until its Back button is pressed; it re-runs this when it closes
        if (_displaySettingsOpen || _trimEditor != null) return;

        _searchOpen = false;
        _videoSearchResultsViewRect.gameObject.SetActive(false);
        if (_libraryOpen) CloseLibrary();
        else _libraryView.gameObject.SetActive(false);
        _levelDetailMenu?.SetActive(false);

        if (_currentVideo == null || !_config.TheaterActive || !_registry.LibrariesAvailable())
        {
            ResetVideoMenu();
            _loggingService.Debug("No video configured");
            return;
        }

        SetupLevelDetailView(_currentVideo);

        //Skip setting up the video menu if it's not showing. Prevents an unnecessary web request for the thumbnail.
        if (!_videoMenuActive)
        {
            ResetVideoMenu();
            _loggingService.Debug("Video Menu is not active");
            return;
        }

        if (_currentVideo.Source.Kind == VideoSourceKind.None)
        {
            ResetVideoMenu();
            if (_currentVideo.forceEnvironmentModifications != true) return;

            _noVideoText.text =
                "This map uses Theater to modify the environment\r\nwithout displaying a video.\r\n\r\nNo configuration options available.";
            SetSearchAndLibraryButtons(false);

            return;
        }

        _noVideoViewRect.gameObject.SetActive(false);
        _videoDetailsViewRect.gameObject.SetActive(true);

        SetButtonState(true);

        _videoTitleText.text = TheaterFileHelpers.FilterEmoji(_currentVideo.title ?? "Untitled Video");
        _videoAuthorText.text = "Author: " + TheaterFileHelpers.FilterEmoji(_currentVideo.author ?? "Unknown Author");
        _videoDurationText.text = "Duration: " + TheaterFileHelpers.SecondsToString(_currentVideo.duration);

        SetThumbnail(_currentVideo.Source.YouTubeId is { } id
            ? $"https://i.ytimg.com/vi/{id}/hqdefault.jpg"
            : null);

        UpdateStatusText(_currentVideo);
        UpdateOffsetControls();
    }

    private void UpdateOffsetControls()
    {
        if (_currentVideo == null) return;

        _videoOffsetText.text = $"{_currentVideo.offset:n0}" + " ms";
        var original = OffsetBaseline(_currentVideo);
        if (original == null || original == _currentVideo.offset)
        {
            _videoOffsetLabel.text = "Video Offset";
        }
        else
        {
            var delta = _currentVideo.offset - original.Value;
            var source = _currentVideo.IsOverlayBacked || _currentVideo.bundledConfig == true ? "default" : "original";
            _videoOffsetLabel.text = $"Video Offset <color=#A0A8B4>({delta.ToString("+#,0;-#,0")} ms from {source})</color>";
        }

        if (CustomizeOffset)
        {
            _customizeOffsetToggle.SetActive(false);
            _offsetControls.SetActive(true);
        }
        else
        {
            _customizeOffsetToggle.SetActive(true);
            _offsetControls.SetActive(false);
        }

        _bsmlParserParams.EmitEvent("update-customize-offset");
        UpdateRevertOffsetButton();
        UpdateAutoSyncButton();
    }

    private void UpdateAutoSyncButton()
    {
        // Already destroyed when this runs from Dispose while the game closes
        if (_autoSyncButton == null) return;

        var active = _currentVideo != null && CustomizeOffset && !_editorBeatmapSelected &&
                     _currentLevel != null && !VideoLoader.IsDlcSong(_currentLevel);
        _autoSyncButton.gameObject.SetActive(active);
        _autoSyncButton.interactable = active && _currentVideo?.DownloadState == DownloadState.Downloaded &&
                                       _autoSyncCts == null && _trimOperation == null && _trimEditor == null;
        if (_videoMenuActive) UpdateTrimButtons(true, TrimSpec.EffectiveTrim(_currentVideo));
        _autoSyncButtonText.text = _autoSyncCts != null ? "Syncing..." : "Auto sync";
    }

    private void UpdateRevertOffsetButton()
    {
        _revertOffsetButton.interactable = _currentVideo is { } video && CanRevert(video);
    }

    private bool CanRevert(VideoConfig video)
    {
        var offset = OffsetBaseline(video);
        var speed = SpeedBaseline(video);
        return (offset != null || speed != null) &&
               ((offset != null && video.offset != offset.Value) ||
                (speed != null && !Mathf.Approximately(video.PlaybackSpeed, speed.Value)) ||
                video.userSettings?.customOffset == true);
    }

    private int? OffsetBaseline(VideoConfig video)
    {
        if (video.IsOverlayBacked) return video.SourceBaselineOffset;
        return video.userSettings?.originalOffset ??
               (video.bundledConfig == true && _currentLevel != null
                   ? _videoLoader.GetBundledConfigOffset(_currentLevel) : null);
    }

    private float? SpeedBaseline(VideoConfig video)
    {
        if (video.IsOverlayBacked) return video.SourceBaselineSpeed;
        return video.userSettings?.originalPlaybackSpeed ??
               (video.bundledConfig == true && _currentLevel != null
                   ? _videoLoader.GetBundledConfigSpeed(_currentLevel) : null);
    }

    public void SetupLevelDetailView(VideoConfig video) => SetupLevelDetailView(video, false);

    private void SetupLevelDetailView(VideoConfig video, bool showReady)
    {
        if (video != _currentVideo || _levelDetailMenu == null) return;

        if (!_config.TheaterActive || !_registry.LibrariesAvailable() || video.Source.Kind == VideoSourceKind.None ||
            video.Resolution.State == ResolveState.None)
        {
            _levelDetailMenu.SetActive(false);
            return;
        }

        // "Video ready!" only sets the text, as before A1: the panel shows it right after a download (the JobEnded
        // refresh activates it) and stays hidden on a plain selection. Every other state shows the panel.
        var readyOnly = video.Resolution.State == ResolveState.Present &&
                        !(_difficultyData?.HasTheater() == false && _extraSongData?.HasTheaterInAnyDifficulty() == false) &&
                        video.ErrorMessage == null;
        if (!readyOnly || showReady) _levelDetailMenu.SetActive(true);
        switch (video.Resolution.State)
        {
            case ResolveState.Present:
                if (_difficultyData?.HasTheater() == false && _extraSongData?.HasTheaterInAnyDifficulty() == false)
                    _levelDetailMenu.SetText("Please add Theater as a suggestion", null, Color.red);
                else if (video.ErrorMessage != null)
                    _levelDetailMenu.SetText(video.ErrorMessage, null, Color.red, Color.red);
                else
                    _levelDetailMenu.SetText("Video ready!", null, Color.green);
                break;
            case ResolveState.Downloading:
                var cancelling = video.DownloadState == DownloadState.Cancelled;
                _levelDetailMenu.SetText(DownloadPhaseText(video), cancelling ? null : "Cancel",
                    cancelling ? Color.red : Color.yellow, Color.red);
                break;
            case ResolveState.Missing:
                if (video.Resolution.IsTrimmed)
                    _levelDetailMenu.SetText(video.Resolution.Message, null, Color.red);
                else if (video.Resolution.Message != null)
                    _levelDetailMenu.SetText(video.Resolution.Message, "Retry", Color.red, Color.red);
                else if (_difficultyData?.HasTheaterRequirement() == true)
                    _levelDetailMenu.SetText("Video required to play this map", "Download", Color.red, Color.green);
                else if (video.Kind is ConfigKind.User or ConfigKind.Authoring)
                    // The user's own choice (Search or WIP), not a mapper suggestion: Theater's blue instead of green
                    _levelDetailMenu.SetText("Video available", "Download Video", OwnVideoBlue, OwnVideoBlue);
                else
                    _levelDetailMenu.SetText("Video available", "Download Video", null, Color.green);
                break;
            case ResolveState.MissingLocal:
            case ResolveState.Unsupported:
            case ResolveState.Blocked:
                _levelDetailMenu.SetText(video.Resolution.Message, null, Color.red);
                break;
            default:
                _loggingService.Warn($"Unexpected Theater level-detail state: {video.Resolution.State}");
                _levelDetailMenu.SetActive(false);
                break;
        }
    }

    private void UpdateStatusText(VideoConfig video)
    {
        if (video != _currentVideo || !_videoMenuActive || !_videoDetailsViewRect.gameObject.activeSelf) return;

        UpdateMediaButtons(true);
        switch (video.Resolution.State)
        {
            case ResolveState.Present:
                _videoStatusText.text = "Downloaded";
                _videoStatusText.color = Color.green;
                break;
            case ResolveState.Downloading:
                _videoStatusText.text = DownloadPhaseText(video);
                _videoStatusText.color = video.DownloadState == DownloadState.Cancelled ? Color.red : Color.yellow;
                break;
            case ResolveState.Missing:
            case ResolveState.MissingLocal:
            case ResolveState.Unsupported:
            case ResolveState.Blocked:
                _videoStatusText.text = video.Resolution.Message ?? "Not downloaded";
                _videoStatusText.color = Color.red;
                break;
            case ResolveState.None:
                _videoStatusText.text = "";
                break;
            default:
                _loggingService.Warn($"Unexpected Theater status state: {video.Resolution.State}");
                _videoStatusText.text = "";
                break;
        }
    }

    private string DownloadPhaseText(VideoConfig video)
    {
        var percentage = Convert.ToInt32(video.DownloadProgress * 100);
        switch (video.DownloadState)
        {
            case DownloadState.Preparing: return "Preparing download...";
            case DownloadState.Downloading: return $"Downloading ({percentage}%)";
            case DownloadState.DownloadingVideo: return $"Downloading video ({percentage}%)";
            case DownloadState.DownloadingAudio: return $"Downloading audio ({percentage}%)";
            case DownloadState.Converting: return GetConversionProgressDisplayString(video);
            case DownloadState.Cancelled: return "Cancelling...";
            default:
                _loggingService.Warn($"Unexpected Theater download phase: {video.DownloadState}");
                return "Downloading";
        }
    }

    private void SetThumbnail(string? url)
    {
        if (url != null && url == _thumbnailURL) return;

        _thumbnailURL = url;

        if (url == null)
        {
            SetThumbnailFromCover(_currentLevel).LogErrors(_loggingService, "Loading cover as thumbnail");
            return;
        }

        _videoThumnnail.SetImageAsync(url);
    }

    private async Task SetThumbnailFromCover(BeatmapLevel? level)
    {
        if (level == null) return;

        var coverSprite = await level.previewMediaData.GetCoverSpriteAsync();
        if (_currentLevel == level && _thumbnailURL == null) _videoThumnnail.sprite = coverSprite;
    }

    public void HandleDidSelectEditorBeatmap(BeatmapDataModel beatmapData, string originalPath)
    {
        _editorBeatmapSelected = true;
        _selectionService.SelectEditor(originalPath);
    }

    public void HandleDidSelectLevel(BeatmapLevel? level)
    {
        _editorBeatmapSelected = false;
        _selectionService.SelectLevel(level);
    }

    private void OnLevelSelected(LevelSelectedArgs levelSelectedArgs)
    {
        if (!_videoMenuInitialized)
        {
            _loggingService.Debug("Initializing video menu (late)");
            Initialize();
        }

        if (levelSelectedArgs.BeatmapData != null)
        {
            _loggingService.Debug("Level selected from VideoMenuUI");
            HandleDidSelectEditorBeatmap(levelSelectedArgs.BeatmapData, levelSelectedArgs.OriginalPath!);
            return;
        }

        HandleDidSelectLevel(levelSelectedArgs.BeatmapLevel);
    }

    private void OnDifficultySelected(ExtraSongDataArgs extraSongDataArgs)
    {
        _extraSongData = extraSongDataArgs.SongData;
        _difficultyData = extraSongDataArgs.SelectedDifficultyData;
        if (_currentVideo != null) SetupLevelDetailView(_currentVideo);
    }

    private void OnSelectionChanged(VideoConfig? config, SelectionChangeReason reason)
    {
        if (reason == SelectionChangeReason.JobProgress)
        {
            if (config == null) return;
            UpdateStatusText(config);
            SetupLevelDetailView(config);
            return;
        }

        _trimParentChecked = false;
        if (reason == SelectionChangeReason.Selected) SyncAnalyzer.ClearEnvelopeCache();
        if (!_trimWriting && reason != SelectionChangeReason.JobEnded) CancelTrim("selection changed");
        CancelAutoSync();
        if (_deleteTicket != null) CloseDeleteVideoModal();
        if (_trashWipGeneration != null) CloseTrashWipModal();
        if (_libraryDeleteKeys != null) CloseLibraryDeleteModal();
        if (reason == SelectionChangeReason.Selected)
        {
            _extraSongData = null;
            _difficultyData = null;
            if (_libraryOpen) CloseLibrary();
            _searchOpen = false;
            _entitledSearchLevel = null;
            _currentLevel = _selectionService.CurrentLevel;
            _searchGeneration++;
            _searchService.StopSearch();
            _searchText = _currentLevel == null ? "" : _currentLevel.songName +
                (!string.IsNullOrEmpty(_currentLevel.songAuthorName) ? " " + _currentLevel.songAuthorName : "");
        }
        else if (_libraryOpen || _searchOpen)
        {
            _currentVideo = config;
            _levelDetailMenu?.SetActive(false);
            if (config != null) SetupLevelDetailView(config, showReady: reason == SelectionChangeReason.JobEnded);
            _levelDetailMenu?.RefreshContent();
            if (_libraryOpen && !_libraryDeleting)
            {
                _libraryStale = true;
                LoadLibrary();
            }
            return;
        }

        _currentVideo = config;
        SetupVideoDetails();
        // A finished download shows "Video ready!" until the next selection, as before A1
        if (reason == SelectionChangeReason.JobEnded && config != null) SetupLevelDetailView(config, showReady: true);
        if (reason != SelectionChangeReason.Selected) _levelDetailMenu?.RefreshContent();
    }

    public void StatusViewerDidEnable(object sender, EventArgs e)
    {
        _videoMenuActive = true;
        _trimParentChecked = false;
        _playbackManager.StopPreview(false);
        _selectionService.CheckForExternalChanges();
        SetupVideoDetails();
    }

    public void StatusViewerDidDisable(object sender, EventArgs e)
    {
        _selectionService.FlushPendingSave();
        CancelAutoSync();
        _videoMenuActive = false;
        CancelTrim("tab closed");
        CloseLibrary();
        _searchOpen = false;
        if (_videoSearchResultsViewRect != null) _videoSearchResultsViewRect.gameObject.SetActive(false);
        CloseDisplaySettings(false);
        if (_deleteTicket != null) CloseDeleteVideoModal();
        if (_trashWipGeneration != null) CloseTrashWipModal();
        _searchGeneration++;
        _searchService.StopSearch();

        try
        {
            _playbackManager.StopPreview(true);
        }
        catch (Exception exception)
        {
            //This can happen when closing the game
            _loggingService.Debug(exception);
        }
    }

    // Remember the starting offset and speed on the first sync change, so "Revert sync" can go back to them
    private void RecordOriginalSync(VideoConfig video) => _selectionService.RecordOriginalSync(video);

    private void ApplyOffset(int offset)
    {
        if (_currentVideo == null) return;

        RecordOriginalSync(_currentVideo);
        ChangeOffset(offset);
    }

    private void ChangeOffset(int delta, bool save = true)
    {
        if (_currentVideo == null) return;

        _currentVideo.offset += delta;
        if (delta != 0) _playbackManager.ApplyOffset(delta);
        UpdateOffsetControls();
        if (save) _selectionService.RequestSaveSync(false);
    }

    private void SaveSync()
    {
        if (!_selectionService.SaveSync(out _)) ShowStatusError("Couldn't save sync settings. See the log.");
    }

    private void OnDeferredSaveFailed(int generation)
    {
        if (_currentVideo?.SelectionGeneration == generation) ShowStatusError("Couldn't save sync settings. See the log.");
    }

    private void ShowStatusError(string message)
    {
        if (_videoStatusText == null) return;
        _videoStatusText.text = message;
        _videoStatusText.color = Color.red;
    }

    [UIAction("on-search-action")]
    [UsedImplicitly]
    public void SearchAction()
    {
        if (_currentLevel == null)
        {
            _loggingService.Warn("Selected level was null on search action");
            return;
        }

        OnQueryAction(_searchText);
        _customListTableData.TableView.ScrollToCellWithIdx(0, TableView.ScrollPositionType.Beginning, false);
        _customListTableData.TableView.ClearSelection();
    }

    private IEnumerator UpdateSearchResults(YTResult result)
    {
        var generation = _searchGeneration;
        var title =
            $"[{TheaterFileHelpers.SecondsToString(result.Duration)}] {TheaterFileHelpers.FilterEmoji(result.Title)}";
        // The subtext is rich text (EnsureRichTextRows), so keep the uploader's name literal.
        var description = $"<noparse>{TheaterFileHelpers.FilterEmoji(result.Author)}</noparse>";

        try
        {
            var stillImage = result.IsStillImage();
            string descriptionAddition;
            if (stillImage)
                descriptionAddition = "Likely a still image";
            else
                descriptionAddition = result.GetQualityString() ?? "";

            if (descriptionAddition.Length > 0) description += "   |   " + descriptionAddition;
        }
        catch (Exception e)
        {
            _loggingService.Warn(e);
        }

        try
        {
            var source = VideoSource.Parse(new VideoConfig(result), null, LocalBase.Binding);
            // Green like the "Downloaded" status; the other format still needs a download, so it takes the Download blue.
            if (_library.TryGetPresent(source, _config.Format, out _, out var otherFormat))
                description += "   |   <color=#00FF00>In library</color>";
            else if (otherFormat)
                description += "   |   <color=#00BEFF>In library (other format)</color>";
        }
        catch (Exception e)
        {
            _loggingService.Debug(e);
        }

        var item = new CustomListTableData.CustomCellInfo(title, description);
        using var request = UnityWebRequestTexture.GetTexture($"https://i.ytimg.com/vi/{result.ID}/mqdefault.jpg");
        yield return request.SendWebRequest();
        if (generation != _searchGeneration) yield break;
        if (request.result == UnityWebRequest.Result.Success)
        {
            var tex = ((DownloadHandlerTexture)request.downloadHandler).texture;
            item.Icon = Sprite.Create(tex, new Rect(0, 0, tex.width, tex.height), Vector2.one * 0.5f, 100, 1);
        }
        else
        {
            _loggingService.Debug(request.error);
        }

        _customListTableData.Data.Add(item);
        _rowResults.Add(result);
        EnsureRichTextRows(_customListTableData);
        _customListTableData.TableView.ReloadDataKeepingPosition();

        _downloadButton.interactable = _selectedCell != -1;
        _downloadButton.transform.Find("Underline").gameObject.GetComponent<Image>().color = Color.green;
        if (!_searchSaveFailed) _searchResultsLoadingText.gameObject.SetActive(false);
    }

    // BSML's list style reuses the game's song cell, whose subtext has rich text off, so the "In library" colour tag
    // printed as text. BSML sets the list's data source once, when the menu is built; wrapping it switches rich text on
    // for every row the table asks for, including rows created later while scrolling. Search and Library both use it.
    private static void EnsureRichTextRows(CustomListTableData list)
    {
        var table = list.TableView;
        if (table.dataSource is not RichTextRows)
            table.SetDataSource(new RichTextRows(list), false);
    }

    private sealed class RichTextRows(CustomListTableData inner) : TableView.IDataSource
    {
        // The song cell's subtext field, looked up by name: naming LevelListTableCell here would need another game
        // assembly reference. Only the subtext gets rich text; titles stay plain.
        private static FieldInfo? _subtextField;

        public float CellSize(int idx) => inner.CellSize(idx);

        public int NumberOfCells() => inner.NumberOfCells();

        public TableCell CellForIdx(TableView tableView, int idx)
        {
            var cell = inner.CellForIdx(tableView, idx);
            // Through object: member lookup on the cell's own type would also need that assembly.
            object row = cell;
            _subtextField ??= row.GetType().GetField("_songAuthorText",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (_subtextField?.GetValue(row) is TMP_Text subtext) subtext.richText = true;
            return cell;
        }
    }

    public void ShowKeyboard()
    {
        _searchKeyboard.SetText(_searchText);
        _bsmlParserParams.EmitEvent("show-keyboard");
    }

    [UIAction("on-refine-action")]
    [UsedImplicitly]
    private void OnRefineAction()
    {
        ShowKeyboard();
    }

    [UIAction("on-delete-video-action")]
    [UsedImplicitly]
    private void OnDeleteVideoAction()
    {
        if (_currentVideo is not { } video) return;

        switch (video.Resolution.State)
        {
            case ResolveState.Downloading when video.DownloadState != DownloadState.Cancelled:
                _selectionService.CancelDownloadForCurrent();
                break;
            case ResolveState.Missing when video.Resolution.IsTrimmed:
                OnMissingTrimAction(video);
                break;
            case ResolveState.Missing when _registry.LibrariesAvailable():
                _selectionService.StartDownloadForCurrent();
                break;
            case ResolveState.Present when video.Resolution.Owner == MediaOwner.TheaterLegacy:
                _deleteTicket = _selectionService.CaptureDeleteVideo();
                if (_deleteTicket != null)
                {
                    _deleteVideoText.text = "Delete this map's video file?" +
                        (video.Source.IsDownloadable ? " You can download it again later." : "");
                    _bsmlParserParams.EmitEvent("show-delete-video");
                }
                break;
        }
    }

    [UIAction("on-delete-video-confirm")]
    [UsedImplicitly]
    private void OnDeleteVideoConfirm()
    {
        var ticket = _deleteTicket;
        CloseDeleteVideoModal();
        if (ticket == null)
        {
            ShowStatusError(VideoSelectionService.SelectionChangedNote);
            return;
        }

        if (!_selectionService.ConfirmDeleteVideo(ticket, out var note) && note != null) ShowStatusError(note);
    }

    [UIAction("on-delete-video-cancel")]
    [UsedImplicitly]
    private void CloseDeleteVideoModal()
    {
        _deleteTicket = null;
        _bsmlParserParams.EmitEvent("hide-delete-video");
    }

    private void RetireForVideoDelete()
    {
        CancelAutoSync();
        _playbackManager.StopPreview(true);
        _playbackManager.StopAndUnloadVideo();
    }

    [UIAction("on-video-off-action")]
    [UsedImplicitly]
    private void OnVideoOffAction()
    {
        CancelAutoSync();
        _playbackManager.StopPreview(true);
        if (!_selectionService.TurnOffForMap(out _))
            ShowStatusError("Couldn't turn the video off for this map. See the log.");
    }

    [UIAction("on-map-video-on-action")]
    [UsedImplicitly]
    private void OnMapVideoOnAction()
    {
        if (!_selectionService.TurnOnForMap(out _))
        {
            const string failure = "\r\nCouldn't turn the video back on. See the log.";
            if (!_noVideoText.text.EndsWith(failure, StringComparison.Ordinal)) _noVideoText.text += failure;
        }
    }

    [UIAction("on-delete-config-action")]
    [UsedImplicitly]
    private void OnDeleteConfigAction()
    {
        switch (_currentVideo?.Kind)
        {
            case ConfigKind.User:
                RetireForTrash();
                if (!_selectionService.Trash(out _))
                    ShowStatusError("Some video settings couldn't be removed. See the log.");
                break;
            case ConfigKind.Authoring:
                // The WIP map's own config can hold hand-made screen and environment settings: confirm first
                _trashWipGeneration = _selectionService.Generation;
                _bsmlParserParams.EmitEvent("show-trash-wip");
                break;
        }
    }

    [UIAction("on-trash-wip-confirm")]
    [UsedImplicitly]
    private void OnTrashWipConfirm()
    {
        var generation = _trashWipGeneration;
        CloseTrashWipModal();
        if (generation == null || generation != _selectionService.Generation || _currentVideo?.Kind != ConfigKind.Authoring)
        {
            ShowStatusError(VideoSelectionService.SelectionChangedNote);
            return;
        }

        RetireForTrash();
        if (!_selectionService.TrashAuthoring(out _))
            ShowStatusError("Some video settings couldn't be removed. See the log.");
    }

    [UIAction("on-trash-wip-cancel")]
    [UsedImplicitly]
    private void CloseTrashWipModal()
    {
        _trashWipGeneration = null;
        _bsmlParserParams.EmitEvent("hide-trash-wip");
    }

    private void RetireForTrash()
    {
        CancelAutoSync();
        _playbackManager.StopPreview(true);
        _playbackManager.StopPlayback();
        _playbackManager.HideVideoPlayer();
        _playbackManager.UnloadVideo();
    }

    [UIAction("on-back-action")]
    [UsedImplicitly]
    private void OnBackAction()
    {
        _searchOpen = false;
        _searchGeneration++;
        _searchService.StopSearch();
        _videoDetailsViewRect.gameObject.SetActive(true);
        _videoSearchResultsViewRect.gameObject.SetActive(false);
        SetupVideoDetails();
    }

    [UIAction("on-query")]
    [UsedImplicitly]
    private void OnQueryAction(string query)
    {
        _searchOpen = true;
        _searchGeneration++;
        _noVideoViewRect.gameObject.SetActive(false);
        _videoDetailsViewRect.gameObject.SetActive(false);
        _videoSearchResultsViewRect.gameObject.SetActive(true);

        ResetSearchView();
        _downloadButton.interactable = false;
        _searchLoadingCoroutine = _coroutineStarter.StartCoroutine(SearchLoadingCoroutine());

        _searchService.Search(query);
        _searchText = query;
    }

    private void SearchProgress(YTResult result)
    {
        //Event is being invoked twice for whatever reason, so keep a list of what has been added before
        if (_searchResults.Contains(result)) return;

        _searchResults.Add(result);
        var updateSearchResultsCoroutine = UpdateSearchResults(result);
        _updateSearchResultsCoroutine = _coroutineStarter.StartCoroutine(updateSearchResultsCoroutine);
    }

    private void SearchFinished()
    {
        if (_searchResults.Count != 0) return;

        ResetSearchView();
        _searchResultsLoadingText.gameObject.SetActive(true);
        _searchResultsLoadingText.SetText(
            "No search results found.\r\nUse the Refine Search button in the bottom right to choose a different search query.");
    }

    private void ResetSearchView()
    {
        _searchGeneration++;
        _rowResults.Clear();
        _searchSaveFailed = false;
        if (_searchLoadingCoroutine != null) _coroutineStarter.StopCoroutine(_searchLoadingCoroutine);
        if (_updateSearchResultsCoroutine != null)
            _coroutineStarter.StopCoroutine(_updateSearchResultsCoroutine);

        if (_customListTableData.Data != null && _customListTableData.Data.Count > 0)
        {
            _customListTableData.Data.Clear();
            _customListTableData.TableView.ReloadData();
        }

        _downloadButton.interactable = false;
        _downloadButton.transform.Find("Underline").gameObject.GetComponent<Image>().color = Color.grey;
        _selectedCell = -1;
        _searchResults.Clear();
        _bsmlParserParams.EmitEvent("hide-keyboard");
    }

    private IEnumerator SearchLoadingCoroutine()
    {
        var count = 0;
        const string loadingText = "Searching for videos, please wait";
        _searchResultsLoadingText.gameObject.SetActive(true);

        //Loading animation
        while (_searchResultsLoadingText.gameObject.activeInHierarchy)
        {
            var periods = string.Empty;
            count++;

            for (var i = 0; i < count; i++) periods += ".";

            if (count == 3) count = 0;

            _searchResultsLoadingText.SetText(loadingText + periods);

            yield return new WaitForSeconds(0.5f);
        }
    }

    [UIAction("on-select-cell")]
    [UsedImplicitly]
    private void OnSelectCell(TableView view, int selection)
    {
        if (selection >= 0 && selection < _rowResults.Count)
        {
            _selectedCell = selection;
            _downloadButton.interactable = true;
        }
        else
        {
            _downloadButton.interactable = false;
            _selectedCell = -1;
        }
    }

    [UIAction("on-download-action")]
    [UsedImplicitly]
    private void OnDownloadAction()
    {
        if (_selectedCell < 0 || _selectedCell >= _rowResults.Count)
        {
            _loggingService.Error("No search row selected on download action");
            return;
        }

        if (!SearchOrLibraryAllowed)
        {
            _loggingService.Info("Refused video choice because Search isn't available for this map.");
            ShowSearchSaveFailure(null);
            return;
        }

        if (!_selectionService.SaveSearchChoice(_rowResults[_selectedCell], out var error))
        {
            ShowSearchSaveFailure(error);
            return;
        }

        _searchService.StopSearch();
        _searchGeneration++;
        _searchOpen = false;
        _videoSearchResultsViewRect.gameObject.SetActive(false);
        SetupVideoDetails();
    }

    private void ShowSearchSaveFailure(string? error)
    {
        _searchSaveFailed = true;
        if (_searchLoadingCoroutine != null) _coroutineStarter.StopCoroutine(_searchLoadingCoroutine);
        _searchResultsLoadingText.gameObject.SetActive(true);
        _searchResultsLoadingText.SetText(error ?? "Couldn't save your video choice. See the log.");
    }

    [UIAction("on-preview-action")]
    [UsedImplicitly]
    private void OnPreviewAction()
    {
        if (_currentVideo?.Resolution.State != ResolveState.Present) return;
        _playbackManager.StartPreview().LogErrors(_loggingService, "Preview");
        SetButtonState(true);
    }

    [UIAction("on-revert-offset-action")]
    [UsedImplicitly]
    private void OnRevertOffsetAction()
    {
        if (_currentVideo is not { } video || !CanRevert(video)) return;

        var offset = OffsetBaseline(video) ?? video.offset;
        var speed = SpeedBaseline(video);
        if (speed != null) video.playbackSpeed = speed.Value;
        if (video.IsOverlayBacked)
            (video.userSettings ??= new UserSettings()).customOffset = false;
        else
            video.userSettings = null;

        _playbackManager.ApplyPlaybackSpeed();
        ChangeOffset(offset - video.offset, save: false);
        SaveSync();
    }

    #region Auto sync

    private static void SetAutoSyncTextWidth(TextMeshProUGUI text, float width)
    {
        var layout = text.GetComponent<LayoutElement>();
        if (layout == null) layout = text.gameObject.AddComponent<LayoutElement>();
        layout.preferredWidth = width;
    }

    [UIAction("on-auto-sync-action")]
    [UsedImplicitly]
    private void OnAutoSyncAction()
    {
        // Flush first: an outside edit found there rebuilds the selection, and the checks must see the result.
        _selectionService.FlushPendingSave();
        if (_autoSyncCts != null || _currentVideo == null || _currentLevel == null || _autoSyncPopupOpen) return;

        var mapPath = _videoLoader.GetMapPath(_currentLevel);
        var songPath = mapPath == null ? null : MapSongFile.Find(mapPath);
        if (songPath == null)
        {
            ShowAutoSyncMessage("Auto sync failed", "Couldn't find this map's song file.");
            return;
        }

        var videoPath = _currentVideo.ResolvedPath;
        if (videoPath == null || !File.Exists(videoPath))
        {
            ShowAutoSyncMessage("Auto sync failed", "Couldn't find the downloaded video file.");
            return;
        }

        _autoSyncVideo = _currentVideo;
        _autoSyncCts = new CancellationTokenSource();
        var token = _autoSyncCts.Token;
        var speed = _currentVideo.PlaybackSpeed;
        UpdateAutoSyncButton();

        _loggingService.Info($"Auto sync: analysing {songPath} against {videoPath} at {speed:0.00}x");
        RunAutoSync(songPath, videoPath, speed, token).LogErrors(_loggingService, "Auto sync");
    }

    private async Task RunAutoSync(string songPath, string videoPath, float speed, CancellationToken token)
    {
        // The run owns this source even if a context change clears the field.
        var runCts = _autoSyncCts!;
        try
        {
            var ffmpegPath = Path.Combine(TheaterFileHelpers.TheaterLibsPath, "ffmpeg.exe");
            var result = await SyncAnalyzer.AnalyzeAsync(ffmpegPath, songPath, videoPath, speed, token, useCache: true);
            if (token.IsCancellationRequested || _currentVideo != _autoSyncVideo || _currentVideo == null) return;

            if (!Mathf.Approximately(_currentVideo.PlaybackSpeed, speed))
            {
                ShowAutoSyncMessage("Auto sync failed", "The playback speed changed while syncing. Press Auto sync again.");
                return;
            }

            var shift = _currentVideo.Resolution.TrimShiftMs;
            result.OffsetMs += shift;
            foreach (var candidate in result.Candidates) candidate.OffsetMs += shift;

            var candidates = string.Join(", ", result.Candidates.Select(candidate =>
                string.Format(CultureInfo.InvariantCulture, "{0:+0;-0;0} ms ({1:0.00})", candidate.OffsetMs, candidate.Score)));
            _loggingService.Info(string.Format(CultureInfo.InvariantCulture,
                "Auto sync: {0}, best {1:0} ms, score {2:0.00}, margin {3:0.00}, agreement {4:P0}, exact slices {5}, {6} ms; candidates: {7}",
                result.Confidence, result.OffsetMs, result.Score, result.Margin, result.Agreement, result.ExactSlices,
                result.TotalMs, candidates));
            ShowAutoSyncResults(result);
        }
        catch (OperationCanceledException)
        {
            _loggingService.Debug("Auto sync cancelled");
        }
        catch (SyncException e)
        {
            _loggingService.Warn($"Auto sync failed: {e.Message}");
            if (!token.IsCancellationRequested && _currentVideo == _autoSyncVideo)
                ShowAutoSyncMessage("Auto sync failed", e.Message);
        }
        catch (Exception e)
        {
            _loggingService.Error(e);
            if (!token.IsCancellationRequested && _currentVideo == _autoSyncVideo)
                ShowAutoSyncMessage("Auto sync failed", "Something went wrong. See the log for details.");
        }
        finally
        {
            if (!token.IsCancellationRequested) _playbackManager.RecheckSync("auto sync analysis");
            runCts.Dispose();
            if (ReferenceEquals(_autoSyncCts, runCts))
            {
                _autoSyncCts = null;
                UpdateAutoSyncButton();
            }
        }
    }

    private static string FormatOffset(int ms) => ms.ToString("+#,0;-#,0;0") + " ms";

    private static string FormatSongTime(double s)
    {
        var total = (int)Math.Floor(s);
        return $"{total / 60}:{total % 60:00}";
    }

    private void OpenAutoSyncPopup()
    {
        if (_autoSyncModal == null) return;

        _autoSyncPopupOpen = true;
        _bsmlParserParams.EmitEvent("show-auto-sync");
    }

    private void HideAutoSyncPopup()
    {
        _autoSyncPopupOpen = false;
        _bsmlParserParams.EmitEvent("hide-auto-sync");
        _autoSyncTriedIndex = -1;
        _autoSyncOffsets.Clear();
        _autoSyncVideo = null;
        _autoSyncTryStart = null;
    }

    private void ShowAutoSyncMessage(string title, string body)
    {
        if (_currentVideo == null) return;

        _autoSyncTitle.text = title;
        _autoSyncSubtitle.text = body + "\n<color=#A0A8B4>Your offset was not changed.</color>";
        _autoSyncRows.SetActive(false);
        _autoSyncOffsets.Clear();
        _autoSyncTriedIndex = -1;
        _autoSyncStartOffset = _currentVideo.offset;
        _autoSyncVideo = _currentVideo;
        OpenAutoSyncPopup();
    }

    private void ShowAutoSyncResults(SyncResult result)
    {
        if (_currentVideo == null) return;
        if (result.Confidence == SyncConfidence.None || result.Candidates.Count == 0)
        {
            ShowAutoSyncMessage("Auto sync couldn't find this song in the video",
                "It may be a different version (live, remix, mashup) or a different speed.");
            return;
        }

        _autoSyncStartOffset = _currentVideo.offset;
        _autoSyncTriedIndex = -1;
        _autoSyncVideo = _currentVideo;
        _autoSyncConfidence = result.Confidence;
        var count = Math.Min(result.Candidates.Count, _autoSyncRowControls.Length);
        _autoSyncOffsets.Clear();
        _autoSyncOffsets.AddRange(result.Candidates.Take(count).Select(candidate => (int)Math.Round(candidate.OffsetMs)));

        _autoSyncTitle.text = count == 1 ? "Auto sync found 1 match" : $"Auto sync found {count} matches";
        SetIdleSubtitle();
        _autoSyncRows.SetActive(true);

        for (var i = 0; i < _autoSyncRowControls.Length; i++)
        {
            var row = _autoSyncRowControls[i];
            row.Row.SetActive(i < count);
            if (i >= count) continue;

            var offset = _autoSyncOffsets[i];
            row.Tag.text = i switch
            {
                0 when _autoSyncConfidence == SyncConfidence.Strong => "<color=#78DC8C>SURE</color>",
                0 => "<color=#F0C85A>BEST GUESS</color>",
                _ => "<color=#A0A8B4>unlikely</color>"
            };
            var pct = Mathf.Clamp(Mathf.RoundToInt(result.Candidates[i].Score * 100f), 0, 100);
            var delta = offset == _autoSyncStartOffset
                ? "same as current"
                : $"{FormatOffset(offset - _autoSyncStartOffset)} from current";
            row.Info.text = $"<color=#A0A8B4>match {pct}%   {delta}</color>";
            row.Apply.interactable = true;
        }

        var showNote = _autoSyncConfidence == SyncConfidence.Unsure &&
                       result.Agreement < SyncSettings.StrongMinAgreement && result.MatchedRanges.Count > 0;
        _autoSyncNote.gameObject.SetActive(showNote);
        if (showNote)
        {
            var ranges = string.Join(", ", result.MatchedRanges.Take(2).Select(range =>
                $"{FormatSongTime(range.StartSeconds)}-{FormatSongTime(range.EndSeconds)}"));
            _autoSyncNote.text = "partial: " + ranges + (result.MatchedRanges.Count > 2 ? ", ..." : "");
        }

        _autoSyncTryStart = result.MatchedRanges.Count > 0 ? (float)result.MatchedRanges[0].StartSeconds : null;
        UpdateAutoSyncTryRows();
        OpenAutoSyncPopup();
    }

    private void SetIdleSubtitle()
    {
        var confidence = _autoSyncConfidence == SyncConfidence.Strong
            ? "<color=#78DC8C>Best match is sure</color>"
            : "<color=#F0C85A>Not sure, try them by ear</color>";
        _autoSyncSubtitle.text = $"Current offset: {FormatOffset(_autoSyncStartOffset)}   {confidence}";
    }

    private void UpdateAutoSyncTryRows()
    {
        for (var i = 0; i < _autoSyncOffsets.Count; i++)
        {
            var row = _autoSyncRowControls[i];
            var trying = i == _autoSyncTriedIndex;
            var offset = FormatOffset(_autoSyncOffsets[i]);
            row.Offset.text = trying ? $"<color=#00BEFF>{offset}</color>" : offset;
            row.TryText.text = trying ? "Trying" : "Try";
            row.Try.interactable = !trying;
        }
    }

    [UIAction("on-auto-sync-try-0")]
    [UsedImplicitly]
    private void OnAutoSyncTry0() => TryAutoSync(0);

    [UIAction("on-auto-sync-try-1")]
    [UsedImplicitly]
    private void OnAutoSyncTry1() => TryAutoSync(1);

    [UIAction("on-auto-sync-try-2")]
    [UsedImplicitly]
    private void OnAutoSyncTry2() => TryAutoSync(2);

    private void TryAutoSync(int i)
    {
        // A save still queued from an offset change during analysis would write the temporary offset below.
        _selectionService.FlushPendingSave();
        if (!_autoSyncPopupOpen || _currentVideo == null || _currentVideo != _autoSyncVideo ||
            i >= _autoSyncOffsets.Count) return;

        var offset = _autoSyncOffsets[i];
        _currentVideo.offset = offset;
        _autoSyncTriedIndex = i;

        var speed = _currentVideo.PlaybackSpeed;
        var kickIn = Math.Max(0, -_currentVideo.GetOffsetInSec(offset) / speed);
        var start = Math.Max(kickIn, i == 0 ? _autoSyncTryStart ?? 0f : 0f);
        if (_currentLevel != null && _currentLevel.songDuration > 0)
            start = Math.Min(start, Math.Max(0f, _currentLevel.songDuration - 10f));

        if (_playbackManager.IsPreviewPlaying) _playbackManager.StopPreview(true);
        _playbackManager.StartPreview(start).LogErrors(_loggingService, "Auto sync preview");

        UpdateAutoSyncTryRows();
        _autoSyncSubtitle.text = $"Trying {FormatOffset(offset)}. Close goes back to {FormatOffset(_autoSyncStartOffset)}.";
        _loggingService.Info($"Auto sync: trying {offset} ms from song time {start:0.0} s");
    }

    [UIAction("on-auto-sync-apply-0")]
    [UsedImplicitly]
    private void OnAutoSyncApply0() => ApplyAutoSync(0);

    [UIAction("on-auto-sync-apply-1")]
    [UsedImplicitly]
    private void OnAutoSyncApply1() => ApplyAutoSync(1);

    [UIAction("on-auto-sync-apply-2")]
    [UsedImplicitly]
    private void OnAutoSyncApply2() => ApplyAutoSync(2);

    private void ApplyAutoSync(int i)
    {
        if (!_autoSyncPopupOpen || _currentVideo == null || _currentVideo != _autoSyncVideo ||
            i >= _autoSyncOffsets.Count) return;

        var target = _autoSyncOffsets[i];
        var playerOffset = _autoSyncTriedIndex >= 0 ? _autoSyncOffsets[_autoSyncTriedIndex] : _autoSyncStartOffset;

        // Revert sync needs the offset from before any temporary preview.
        _currentVideo.offset = _autoSyncStartOffset;
        RecordOriginalSync(_currentVideo);
        _currentVideo.offset = target;
        SaveSync();

        // Like the offset buttons: also moves the video that plays behind the song select, not just Preview
        if (target != playerOffset) _playbackManager.ApplyOffset(target - playerOffset);

        _loggingService.Info($"Auto sync: applied {target} ms (was {_autoSyncStartOffset} ms)");
        HideAutoSyncPopup();
        UpdateOffsetControls();
        _previewButtonText.text = _playbackManager.IsPreviewPlaying ? "Stop preview" : "Preview";
    }

    [UIAction("on-auto-sync-close")]
    [UsedImplicitly]
    private void CloseAutoSyncPopup()
    {
        if (!_autoSyncPopupOpen) return;

        if (_autoSyncTriedIndex >= 0 && _autoSyncVideo != null)
        {
            _autoSyncVideo.offset = _autoSyncStartOffset;
            try
            {
                if (_playbackManager.IsPreviewPlaying) _playbackManager.StopPreview(true);
            }
            catch (Exception exception)
            {
                // This can happen when closing the game, as in StatusViewerDidDisable
                _loggingService.Debug(exception);
            }
        }

        HideAutoSyncPopup();
        if (_currentVideo != null) UpdateOffsetControls();
        _previewButtonText.text = _playbackManager.IsPreviewPlaying ? "Stop preview" : "Preview";
    }

    private void CancelAutoSync()
    {
        if (_autoSyncCts != null)
        {
            _autoSyncCts.Cancel();
            _autoSyncCts = null;
            UpdateAutoSyncButton();
        }

        if (_autoSyncPopupOpen) CloseAutoSyncPopup();
    }

    #endregion

    #region Display view

    [UIValue("display-theater-enabled")]
    public bool DisplayTheaterEnabled
    {
        get => _displaySettings.TheaterEnabled;
        set => _displaySettings.TheaterEnabled = value;
    }

    [UIValue("display-brightness")]
    public int DisplayBrightness
    {
        get => _displaySettings.Brightness;
        set => _displaySettings.Brightness = value;
    }

    [UIValue("display-brightness-limit")]
    public int DisplayBrightnessLimit
    {
        get => _displaySettings.BrightnessLimit;
        set => _displaySettings.BrightnessLimit = value;
    }

    [UIValue("display-screen-size")]
    public int DisplayScreenSize
    {
        get => _displaySettings.ScreenScale;
        set => _displaySettings.ScreenScale = value;
    }

    [UIValue("display-corner-roundness")]
    public int DisplayCornerRoundness
    {
        get => _displaySettings.CornerRoundness;
        set => _displaySettings.CornerRoundness = value;
    }

    [UIValue("display-edge-softness")]
    public int DisplayEdgeSoftness
    {
        get => _displaySettings.EdgeSoftness;
        set => _displaySettings.EdgeSoftness = value;
    }

    [UIValue("display-bloom")]
    public int DisplayBloom
    {
        get => _displaySettings.Bloom;
        set => _displaySettings.Bloom = value;
    }

    [UIAction("format-percent")]
    [UsedImplicitly]
    private string FormatPercent(object value)
    {
        return DisplaySettings.FormatPercent(value);
    }

    [UIAction("format-brightness-limit")]
    [UsedImplicitly]
    private string FormatBrightnessLimit(object value) => DisplaySettings.FormatBrightnessLimit(value);

    [UIAction("format-speed")]
    [UsedImplicitly]
    private string FormatSpeed(object value) => Convert.ToSingle(value).ToString("0.00", CultureInfo.InvariantCulture) + "x";

    [UIAction("on-display-settings-action")]
    [UsedImplicitly]
    private void OnDisplaySettingsAction()
    {
        // The video keeps playing behind this view, so slider changes can be judged live
        _displaySettingsOpen = true;
        _searchOpen = false;
        _bsmlParserParams.EmitEvent("hide-keyboard");
        _noVideoViewRect.gameObject.SetActive(false);
        _videoDetailsViewRect.gameObject.SetActive(false);
        _videoSearchResultsViewRect.gameObject.SetActive(false);
        _displaySettingsViewRect.gameObject.SetActive(true);
        _bsmlParserParams.EmitEvent("refresh-display-values");
        _playbackManager.SetBrightnessPreview(true);
    }

    [UIAction("on-display-settings-back-action")]
    [UsedImplicitly]
    private void OnDisplaySettingsBackAction()
    {
        CloseDisplaySettings(true);
    }

    private void CloseDisplaySettings(bool refreshMenu)
    {
        if (!_displaySettingsOpen) return;

        _displaySettingsOpen = false;
        _playbackManager.SetBrightnessPreview(false);
        _displaySettingsViewRect.gameObject.SetActive(false);
        if (refreshMenu) SetupVideoDetails();
    }

    [UIAction("on-turn-on-action")]
    [UsedImplicitly]
    private void OnTurnOnAction()
    {
        _displaySettings.TheaterEnabled = true;
    }

    private void OnTheaterEnabledChanged(bool enabled)
    {
        CancelAutoSync();
        _selectionService.Reselect();
        if (enabled && _displaySettingsOpen) _playbackManager.SetBrightnessPreview(true);
    }

    #endregion

    [UIAction("on-offset-decrease-action-high")]
    [UsedImplicitly]
    private void DecreaseOffsetHigh()
    {
        ApplyOffset(-1000);
    }

    [UIAction("on-offset-decrease-action-mid")]
    [UsedImplicitly]
    private void DecreaseOffsetMid()
    {
        ApplyOffset(-100);
    }

    [UIAction("on-offset-decrease-action-low")]
    [UsedImplicitly]
    private void DecreaseOffsetLow()
    {
        ApplyOffset(-20);
    }

    [UIAction("on-offset-decrease-action-fine")]
    [UsedImplicitly]
    private void DecreaseOffsetFine()
    {
        ApplyOffset(-5);
    }

    [UIAction("on-offset-increase-action-high")]
    [UsedImplicitly]
    private void IncreaseOffsetHigh()
    {
        ApplyOffset(1000);
    }

    [UIAction("on-offset-increase-action-mid")]
    [UsedImplicitly]
    private void IncreaseOffsetMid()
    {
        ApplyOffset(100);
    }

    [UIAction("on-offset-increase-action-low")]
    [UsedImplicitly]
    private void IncreaseOffsetLow()
    {
        ApplyOffset(20);
    }

    [UIAction("on-offset-increase-action-fine")]
    [UsedImplicitly]
    private void IncreaseOffsetFine()
    {
        ApplyOffset(5);
    }

    private string GetConversionProgressDisplayString(VideoConfig config)
    {
        var convertingText = config.ConvertingProgress.HasValue
            ? $"Converting ({config.ConvertingProgress:##}%)"
            : "Converting...";

        return convertingText;
    }
}

public class VideoMenuStatus : MonoBehaviour
{
    public event EventHandler DidEnable = null!;
    public event EventHandler DidDisable = null!;

    private void OnEnable()
    {
        var handler = DidEnable;

        handler.Invoke(this, EventArgs.Empty);
    }

    private void OnDisable()
    {
        var handler = DidDisable;

        handler.Invoke(this, EventArgs.Empty);
    }
}
