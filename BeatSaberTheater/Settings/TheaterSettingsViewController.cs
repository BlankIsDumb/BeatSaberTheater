using BeatSaberTheater.Video.Selection;
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BeatSaberMarkupLanguage.Attributes;
using BeatSaberMarkupLanguage.Parser;
using BeatSaberMarkupLanguage.ViewControllers;
using BeatSaberTheater.Library;
using BeatSaberTheater.Util;
using HMUI;
using JetBrains.Annotations;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using ImportState = BeatSaberTheater.Library.LegacyImport.ImportState;
using ScanOutcome = BeatSaberTheater.Library.LegacyImport.ScanOutcome;
using StopReason = BeatSaberTheater.Library.LegacyImport.StopReason;
using Zenject;

namespace BeatSaberTheater.Settings;

[ViewDefinition("BeatSaberTheater.Settings.Views.settings.bsml")]
internal class TheaterSettingsViewController
    : BSMLAutomaticViewController
{
    [Inject] private LoggingService _loggingService = null!;
    [Inject] private PluginConfig _config = null!;
    [Inject] private VideoSelectionService _selectionService = null!;
    [Inject] private DisplaySettings _displaySettings = null!;
    [Inject] private LegacyImport _legacyImport = null!;
    [UIParams] private readonly BSMLParserParams? _parserParams = null;

    [UIComponent("legacy-find")] private readonly Button _legacyFind = null!;
    [UIComponent("legacy-action")] private readonly Button _legacyAction = null!;
    [UIComponent("legacy-action")] private readonly TextMeshProUGUI _legacyActionLabel = null!;
    [UIComponent("legacy-status")] private readonly TextMeshProUGUI _legacyStatus = null!;
    [UIComponent("legacy-confirm-text")] private readonly TextMeshProUGUI _legacyConfirmText = null!;
    [UIComponent("legacy-map-list")] private readonly RectTransform _legacyMapList = null!;
    [UIComponent("legacy-map-files")] private readonly TextPageScrollView _legacyMapFiles = null!;
    private bool _legacySubscribed;
    private int? _legacyModalGeneration;

    [UIValue("modes")][UsedImplicitly] private List<object> _qualityModes = VideoQuality.GetModeList();
    [UIValue("formats")][UsedImplicitly] private List<object> _videoFormats = VideoFormats.GetFormatList();
    private const string SyncCorrectionBeforeFirstNoteText = "Before first note";
    private const string SyncCorrectionAnyTimeText = "Any time";
    [UIValue("sync-correction-modes")][UsedImplicitly]
    private List<object> _syncCorrectionModes = new() { SyncCorrectionBeforeFirstNoteText, SyncCorrectionAnyTimeText };

    // The on/off switch, bloom and corner roundness are shared with the Display view in the Theater tab
    [UIValue("show-video")]
    public bool TheaterEnabled
    {
        get => _displaySettings.TheaterEnabled;
        set => _displaySettings.TheaterEnabled = value;
    }

    [UIValue("wait-for-video")]
    public bool WaitForVideoBeforeSong
    {
        get => _config.WaitForVideoBeforeSong;
        set => _config.WaitForVideoBeforeSong = value;
    }

    [UIValue("override-environment")]
    public bool OverrideEnvironment
    {
        get => _config.OverrideEnvironment;
        set => _config.OverrideEnvironment = value;
    }

    [UIValue("disable-custom-platforms")]
    public bool DisableCustomPlatforms
    {
        get => _config.DisableCustomPlatforms;
        set => _config.DisableCustomPlatforms = value;
    }

    [UIValue("enable-360-rotation")]
    public bool Enable360Rotation
    {
        get => _config.Enable360Rotation;
        set => _config.Enable360Rotation = value;
    }

    [UIValue("bloom-intensity")]
    public int BloomIntensity
    {
        get => _displaySettings.Bloom;
        set => _displaySettings.Bloom = value;
    }

    [UIValue("corner-roundness")]
    public int CornerRoundness
    {
        get => _displaySettings.CornerRoundness;
        set => _displaySettings.CornerRoundness = value;
    }

    [UIValue("video-lead")]
    public int VideoLeadMs
    {
        get => _config.VideoLeadMs;
        set => _config.VideoLeadMs = Math.Max(0, Math.Min(150, value));
    }

    [UIValue("sync-correction")]
    public string SyncCorrection
    {
        get => _config.SyncCorrectionAnyTime ? SyncCorrectionAnyTimeText : SyncCorrectionBeforeFirstNoteText;
        set => _config.SyncCorrectionAnyTime = value == SyncCorrectionAnyTimeText;
    }

    [UIValue("curved-screen")]
    public bool CurvedScreen
    {
        get => _config.CurvedScreen;
        set => _config.CurvedScreen = value;
    }

    [UIValue("transparency-enabled")]
    public bool TransparencyEnabled
    {
        get => _config.TransparencyEnabled;
        set => _config.TransparencyEnabled = value;
        // if (value)
        //     PlaybackController.Instance.VideoPlayer.HideScreenBody();
        // else
        //     PlaybackController.Instance.VideoPlayer.ShowScreenBody();
    }

    [UIValue("color-blending-enabled")]
    public bool ColorBlendingEnabled
    {
        get => _config.ColorBlendingEnabled;
        set => _config.ColorBlendingEnabled = value;
        // PlaybackController.Instance.VideoPlayer.screenController.EnableColorBlending(value);
    }

    [UIValue("cover-enabled")]
    public bool CoverEnabled
    {
        get => _config.CoverEnabled;
        set => _config.CoverEnabled = value;
    }

    [UIValue("quality")]
    public string QualityMode
    {
        get => VideoQuality.ToName(_config.QualityMode);
        set => _config.QualityMode = VideoQuality.FromName(value);
    }

    [UIValue("format")]
    public string Format
    {
        get => VideoFormats.ToName(_config.Format);
        set
        {
            var format = VideoFormats.FromName(value);
            if (_config.Format == format) return;
            _config.Format = format;
            _selectionService.OnFormatChanged();
        }
    }

    [UIValue("download-timeout-seconds")]
    public string DownloadTimeoutSeconds
    {
        get => _config.DownloadTimeoutSeconds.ToString();
        set
        {
            if (int.TryParse(value, out var timeout))
            {
                _config.DownloadTimeoutSeconds = timeout;
            }
        }
    }

    [UIValue("search-timeout-seconds")]
    public string SearchTimeoutSeconds
    {
        get => _config.SearchTimeoutSeconds.ToString();
        set
        {
            if (int.TryParse(value, out var timeout))
            {
                _config.SearchTimeoutSeconds = timeout;
            }
        }
    }

    [UIValue("ytdlp-auto-config")]
    public bool YtDlpAutoConfig
    {
        get => _config.YtDlpAutoConfig;
        set => _config.YtDlpAutoConfig = value;
    }

    [UIAction("find-old-videos")]
    [UsedImplicitly]
    private void FindOldVideos() => _legacyImport.Scan();

    [UIAction("legacy-import-action")]
    [UsedImplicitly]
    private void LegacyImportAction()
    {
        if (_legacyImport.State != ImportState.Idle)
        {
            _legacyImport.Stop();
            return;
        }

        if (_legacyImport.LatestScan is not { Current: true, Actionable: > 0 } scan) return;

        _legacyModalGeneration = scan.Generation;
        var copy = LegacyImport.Size(scan.BytesToCopy);
        var delete = LegacyImport.Size(scan.BytesToDelete);
        // Choose by count, not bytes, so a tiny file never reads as "0.0 MB is copied". Actionable work always has a
        // copy or an approved delete, so at least one clause applies.
        var copies = scan.Count(ScanOutcome.Import) > 0;
        var deletes = scan.DeletionSet.Any();
        var work = !copies ? $"{delete} of old copies is deleted."
            : !deletes ? $"{copy} is copied. The old copies stay."
            : $"{copy} is copied, then {delete} of old copies is deleted.";
        _legacyConfirmText.text = $"Move {scan.Actionable} {(scan.Actionable == 1 ? "video" : "videos")} into the " +
            $"library? {work} Sync settings don't change.";

        // The map folder's own name already holds the song and mapper, and it's unique.
        var files = scan.MapDeletes.Select(group =>
            $"{group.Folder.RelativeName}: {Path.GetFileName(group.Path)} " +
            $"({LegacyImport.Size(group.Stamp.Length)})").ToArray();
        _legacyMapList.gameObject.SetActive(files.Length > 0);
        // Show first: TextPageScrollView.SetText sizes its scroll range from the text's preferred height, which an
        // inactive (hidden) text doesn't compute.
        _parserParams?.EmitEvent("show-legacy-import");
        if (files.Length > 0)
        {
            // The display names and filenames are data, so TMP should render any markup in them literally.
            var text = _legacyMapFiles.GetComponentInChildren<TextMeshProUGUI>(true);
            if (text != null) text.richText = false;
            var lines = string.Join("\n", files);
            SetLegacyMapFiles(lines);
            StartCoroutine(SetLegacyMapFilesAfterLayout(lines, scan.Generation));
        }
    }

    private void SetLegacyMapFiles(string lines)
    {
        _legacyMapFiles.SetText(lines);
        _legacyMapFiles.ScrollTo(0, false);
    }

    // The modal's layout settles on the next frame, so size the scroll range again once it has.
    private IEnumerator SetLegacyMapFilesAfterLayout(string lines, int generation)
    {
        yield return null;
        if (_legacyModalGeneration != generation) yield break;
        Canvas.ForceUpdateCanvases();
        SetLegacyMapFiles(lines);
    }

    [UIAction("confirm-legacy-import")]
    [UsedImplicitly]
    private void ConfirmLegacyImport()
    {
        var generation = _legacyModalGeneration;
        CloseLegacyImport();
        if (generation.HasValue) _legacyImport.Import(generation.Value);
    }

    [UIAction("cancel-legacy-import")]
    [UsedImplicitly]
    private void CloseLegacyImport()
    {
        if (!_legacyModalGeneration.HasValue) return;
        _legacyModalGeneration = null;
        _parserParams?.EmitEvent("hide-legacy-import");
    }

    private void RenderLegacyImport()
    {
        var state = _legacyImport.State;
        var scan = _legacyImport.LatestScan;
        var idle = state == ImportState.Idle;
        _legacyFind.interactable = idle;
        _legacyAction.interactable = !idle || scan is { Current: true, Actionable: > 0 };
        _legacyActionLabel.text = idle ? "Import..." : "Stop";

        var (completed, total) = _legacyImport.Progress;
        _legacyStatus.text = state switch
        {
            ImportState.Scanning => "Checking...",
            ImportState.Importing => $"Importing {completed} of {total}...",
            ImportState.Paused => "Paused while you play. It continues in the menu.",
            _ => LegacyIdleStatus()
        };
    }

    private string LegacyIdleStatus()
    {
        var lines = new List<string>();
        if (_legacyImport.LatestRun is { } run)
        {
            if (run.Stop == StopReason.Stopped)
                lines.Add($"Stopped after {run.Completed} of {run.Total}. Run it again to continue.");
            else if (run.Stop == StopReason.OutOfSpace)
                lines.Add("Stopped: not enough free space on the library drive.");
            else
            {
                var summary = $"Done: {run.Moved} moved";
                if (run.Merged > 0) summary += $", {run.Merged} already in the library";
                if (run.Kept > 0) summary += $", {run.Kept} old copies kept";
                if (run.Failed > 0) summary += $", {run.Failed} failed (see the log)";
                lines.Add(summary + ".");
            }
        }

        if (_legacyImport.Notice is { } notice) lines.Add(notice);
        else if (_legacyImport.LatestScan is { Current: true } scan)
        {
            if (scan.Actionable == 0) lines.Add("No old videos to import.");
            var imports = scan.Count(ScanOutcome.Import);
            var different = scan.Count(ScanOutcome.Keep);
            var skipped = scan.Count(ScanOutcome.Skip);
            var unused = scan.Count(ScanOutcome.Unused);
            if (imports > 0) lines.Add($"To move into the library: {imports} ({LegacyImport.Size(scan.BytesToCopy)})");
            if (scan.Merges > 0) lines.Add($"Already in the library: {scan.Merges} (old copies will be removed)");
            if (scan.Vetoed > 0) lines.Add($"Old copies that stay because something still needs them: {scan.Vetoed}");
            if (different > 0) lines.Add($"Different from the library copy, left alone: {different}");
            if (skipped > 0) lines.Add($"Skipped: {skipped} (see the log)");
            if (unused > 0) lines.Add($"Not used by any config, left alone: {unused}");
        }

        return lines.Count == 0 ? "Not checked yet." : string.Join("\n", lines);
    }

    public override void DidActivate(bool firstActivation, bool addedToHierarchy, bool screenSystemEnabling)
    {
        base.DidActivate(firstActivation, addedToHierarchy, screenSystemEnabling);
        if (!_legacySubscribed)
        {
            _legacyImport.StateChanged += RenderLegacyImport;
            _legacySubscribed = true;
        }
        RenderLegacyImport();

        // Values may have been changed in the Theater tab's Display view since this screen was built
        _parserParams?.EmitEvent("refresh-values");
    }

    public override void DidDeactivate(bool removedFromHierarchy, bool screenSystemDisabling)
    {
        if (_legacySubscribed)
        {
            _legacyImport.StateChanged -= RenderLegacyImport;
            _legacySubscribed = false;
        }
        CloseLegacyImport();
        base.DidDeactivate(removedFromHierarchy, screenSystemDisabling);
        try
        {
            //Throws NRE if the settings menu is open while the plugin gets disabled (e.g. by closing the game)
            // PlaybackController.Instance.VideoPlayer.FadeOut(FADE_DURATION);
            // PlaybackController.Instance.VideoPlayer.SetDefaultMenuPlacement();
        }
        catch (Exception e)
        {
            _loggingService.Debug(e);
        }
    }
}
