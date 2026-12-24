using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BeatSaberMarkupLanguage.Attributes;
using BeatSaberTheater.Library;
using BeatSaberTheater.Playback;
using BeatSaberTheater.Sync;
using BeatSaberTheater.Sync.Trim;
using BeatSaberTheater.Util;
using BeatSaberTheater.Video.Config;
using BeatSaberTheater.Video.Selection;
using BS_Utils.Utilities;
using HMUI;
using IPA.Utilities.Async;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using Zenject;
using Format = BeatSaberTheater.Settings.VideoFormats.Format;

namespace BeatSaberTheater.VideoMenu;

public partial class VideoMenuUI
{
    private const string TrimParentBlocked = "The full video's library folder can't be verified (see log).";
    private const string TrimAddCutHint = "Tap the video bar where the video should continue, then press Align.";
    private const string TrimAlignRefused =
        "Align couldn't match the audio near this jump. Move the jump closer and try again.";
    private static readonly Color TrimViolet = new(190f / 255f, 130f / 255f, 1f);
    private static readonly Color TrimAmber = new(240f / 255f, 200f / 255f, 90f / 255f);
    private static readonly Color TrimDark = new(60f / 255f, 66f / 255f, 78f / 255f);
    private static readonly int[] TrimNudgeSteps = { -10000, -1000, -100, -20, 20, 100, 1000, 10000 };
    private static bool _trimLayoutLogged;

    [UIComponent("trim-button")] private readonly Button _trimButton = null!;
    [UIComponent("trim-remove-status")] private readonly Button _trimRemoveStatus = null!;
    [UIComponent("trim-badge")] private readonly TextMeshProUGUI _trimBadge = null!;
    [UIComponent("trim-status")] private readonly TextMeshProUGUI _trimStatus = null!;
    [UIComponent("trim-song-length")] private readonly TextMeshProUGUI _trimSongLength = null!;
    [UIComponent("trim-video-length")] private readonly TextMeshProUGUI _trimVideoLength = null!;
    [UIComponent("trim-time")] private readonly TextMeshProUGUI _trimTime = null!;
    [UIComponent("trim-cut-description")] private readonly TextMeshProUGUI _trimCutDescription = null!;
    [UIComponent("trim-nudge-value")] private readonly TextMeshProUGUI _trimNudgeValue = null!;
    [UIComponent("trim-hint")] private readonly TextMeshProUGUI _trimHint = null!;
    [UIComponent("trim-back5")] private readonly Button _trimBack5 = null!;
    [UIComponent("trim-play")] private readonly Button _trimPlay = null!;
    [UIComponent("trim-forward5")] private readonly Button _trimForward5 = null!;
    [UIComponent("trim-go-cut")] private readonly Button _trimGoCut = null!;
    [UIComponent("trim-prev")] private readonly Button _trimPrev = null!;
    [UIComponent("trim-next")] private readonly Button _trimNext = null!;
    [UIComponent("trim-mode-cut")] private readonly Button _trimModeCut = null!;
    [UIComponent("trim-mode-jump")] private readonly Button _trimModeJump = null!;
    [UIComponent("trim-auto")] private readonly Button _trimAuto = null!;
    [UIComponent("trim-results")] private readonly Button _trimResults = null!;
    [UIComponent("trim-align")] private readonly Button _trimAlign = null!;
    [UIComponent("trim-add")] private readonly Button _trimAdd = null!;
    [UIComponent("trim-delete")] private readonly Button _trimDelete = null!;
    [UIComponent("trim-reset")] private readonly Button _trimReset = null!;
    [UIComponent("trim-confirm")] private readonly Button _trimConfirm = null!;
    [UIComponent("trim-remove")] private readonly Button _trimRemove = null!;
    [UIObject("trim-view")] private readonly GameObject _trimView = null!;
    [UIObject("trim-layout")] private readonly GameObject _trimLayout = null!;
    [UIObject("trim-timeline")] private readonly GameObject _trimTimeline = null!;
    [UIObject("trim-song-row")] private readonly GameObject _trimSongRow = null!;
    [UIObject("trim-video-row")] private readonly GameObject _trimVideoRow = null!;
    [UIObject("trim-nudge-row")] private readonly GameObject _trimNudgeRow = null!;
    [UIComponent("trim-modal-text")] private readonly TextMeshProUGUI _trimModalText = null!;
    [UIComponent("trim-modal-primary")] private readonly Button _trimModalPrimary = null!;
    [UIComponent("trim-modal-cancel")] private readonly Button _trimModalCancel = null!;

    [UIComponent("trim-plans-title")] private readonly TextMeshProUGUI _trimPlansTitle = null!;
    [UIComponent("trim-plans-subtitle")] private readonly TextMeshProUGUI _trimPlansSubtitle = null!;
    [UIObject("trim-plan-row-0")] private readonly GameObject _trimPlanRow0 = null!;
    [UIObject("trim-plan-row-1")] private readonly GameObject _trimPlanRow1 = null!;
    [UIObject("trim-plan-row-2")] private readonly GameObject _trimPlanRow2 = null!;
    [UIComponent("trim-plan-main-0")] private readonly TextMeshProUGUI _trimPlanMain0 = null!;
    [UIComponent("trim-plan-main-1")] private readonly TextMeshProUGUI _trimPlanMain1 = null!;
    [UIComponent("trim-plan-main-2")] private readonly TextMeshProUGUI _trimPlanMain2 = null!;
    [UIComponent("trim-plan-note-0")] private readonly TextMeshProUGUI _trimPlanNote0 = null!;
    [UIComponent("trim-plan-note-1")] private readonly TextMeshProUGUI _trimPlanNote1 = null!;
    [UIComponent("trim-plan-note-2")] private readonly TextMeshProUGUI _trimPlanNote2 = null!;
    [UIComponent("trim-plan-tag-0")] private readonly TextMeshProUGUI _trimPlanTag0 = null!;
    [UIComponent("trim-plan-tag-1")] private readonly TextMeshProUGUI _trimPlanTag1 = null!;
    [UIComponent("trim-plan-tag-2")] private readonly TextMeshProUGUI _trimPlanTag2 = null!;
    [UIComponent("trim-plan-match-0")] private readonly TextMeshProUGUI _trimPlanMatch0 = null!;
    [UIComponent("trim-plan-match-1")] private readonly TextMeshProUGUI _trimPlanMatch1 = null!;
    [UIComponent("trim-plan-match-2")] private readonly TextMeshProUGUI _trimPlanMatch2 = null!;
    [UIComponent("trim-plan-try-0")] private readonly Button _trimPlanTry0 = null!;
    [UIComponent("trim-plan-try-1")] private readonly Button _trimPlanTry1 = null!;
    [UIComponent("trim-plan-try-2")] private readonly Button _trimPlanTry2 = null!;
    [UIComponent("trim-plan-apply-0")] private readonly Button _trimPlanApply0 = null!;
    [UIComponent("trim-plan-apply-1")] private readonly Button _trimPlanApply1 = null!;
    [UIComponent("trim-plan-apply-2")] private readonly Button _trimPlanApply2 = null!;

    private TrimRenderer _trimRenderer = null!;
    private HoverHint? _trimButtonHint;
    private Button[] _trimNudges = Array.Empty<Button>();
    private (GameObject Row, TextMeshProUGUI Main, TextMeshProUGUI Note, TextMeshProUGUI Tag, TextMeshProUGUI Match,
        Button Try, Button Apply)[] _trimPlanRows = Array.Empty<(GameObject, TextMeshProUGUI, TextMeshProUGUI,
        TextMeshProUGUI, TextMeshProUGUI, Button, Button)>();
    private TrimTrack? _songTrack;
    private TrimTrack? _videoTrack;
    private bool _trimDisposed;
    private bool _trimWriting;
    private bool _trimInGame;
    private bool _trimParentChecked;
    private bool _trimPlansOpen;
    private bool? _trimPlayShown;
    private long _trimHeadTenths = -1;
    private AssetFolderState _trimParentState;
    private Editor? _trimEditor;
    private RenderOperation? _trimOperation;

    private sealed class Editor(TrimTicket ticket, string parent, double songMs, TrimSpec? existing)
    {
        internal readonly CancellationTokenSource Lifetime = new();
        internal readonly TrimTicket Ticket = ticket;
        internal readonly string Parent = parent;
        internal readonly double SongMs = songMs;
        internal readonly TrimSpec? Existing = existing;
        internal TrimVideo? Video;
        internal ParentProbe? ParentProbe;
        internal string? SongPath;
        internal TrimPiece[] Pieces = Array.Empty<TrimPiece>();
        internal TrimPiece[] Opening = Array.Empty<TrimPiece>();
        internal TrimTarget[] Targets = Array.Empty<TrimTarget>();
        internal int Selected;
        internal bool Analyzing;
        internal string? Validation;
        internal string Status = "";
        internal bool StatusError;
        // The playhead, in song time. It moves with the song clock only while the editor's own session plays.
        internal double PlayheadMs;
        // The session the editor started for itself (Still or Playing), and a running Try from the plans modal
        internal TrimPreview? OwnSession;
        internal TrimPreview? TrySession;
        internal int TryCut;
        // Set when a session ended; the 10 Hz poll re-enters the still frame (never from inside the teardown)
        internal bool StillPending;
        internal bool PreviewFailed;
        // A coalesced restart while playing (seeks and the 5 s steps), in realtime seconds
        internal float? RestartAt;
        // The latest drag position on the song track; the poll applies it
        internal float? DragFraction;
        internal bool JumpMode;
        internal List<TrimPlanOption> Plans = new();
        internal IReadOnlyList<TrimPiece>? DrawnPieces;
        internal int DrawnCut = -1;
        internal bool DrawnValid;
    }

    private sealed class RenderOperation
    {
        internal readonly CancellationTokenSource Cancellation = new();
        internal readonly TrimRenderProgress Progress = new();
        internal bool Committed;
        internal bool Rendering;
    }

    [Inject]
    private void InjectTrim(TrimRenderer renderer)
    {
        _trimRenderer = renderer;
    }

    private void InitializeTrim()
    {
        _trimButtonHint = _trimButton.GetComponent<HoverHint>();
        _trimNudges = _trimNudgeRow.GetComponentsInChildren<Button>(true)
            .Where(button => button != _trimModeCut && button != _trimModeJump).ToArray();
        _trimPlanRows =
        [
            (_trimPlanRow0, _trimPlanMain0, _trimPlanNote0, _trimPlanTag0, _trimPlanMatch0, _trimPlanTry0, _trimPlanApply0),
            (_trimPlanRow1, _trimPlanMain1, _trimPlanNote1, _trimPlanTag1, _trimPlanMatch1, _trimPlanTry1, _trimPlanApply1),
            (_trimPlanRow2, _trimPlanMain2, _trimPlanNote2, _trimPlanTag2, _trimPlanMatch2, _trimPlanTry2, _trimPlanApply2)
        ];
        // BSML's text tag has no LayoutElement to receive preferred-width.
        SetAutoSyncTextWidth(_trimStatus, 100f);
        SetAutoSyncTextWidth(_trimTime, 24f);
        SetAutoSyncTextWidth(_trimCutDescription, 80f);
        SetAutoSyncTextWidth(_trimNudgeValue, 14f);
        SetAutoSyncTextWidth(_trimHint, 100f);
        SetAutoSyncTextWidth(_trimPlansSubtitle, 104f);
        BSEvents.gameSceneLoaded += OnTrimGameplay;
        BSEvents.menuSceneLoaded += OnTrimMenu;
        _playbackManager.TrimPreviewError += OnTrimPreviewError;
        _playbackManager.TrimPreviewEnded += OnTrimPreviewEnded;
    }

    private void DisposeTrim()
    {
        _trimDisposed = true;
        BSEvents.gameSceneLoaded -= OnTrimGameplay;
        BSEvents.menuSceneLoaded -= OnTrimMenu;
        _playbackManager.TrimPreviewError -= OnTrimPreviewError;
        _playbackManager.TrimPreviewEnded -= OnTrimPreviewEnded;
        CancelTrim("menu disposed");
    }

    private void OnTrimGameplay()
    {
        _trimInGame = true;
        CancelTrim("song started");
    }

    private void OnTrimMenu() => _trimInGame = false;

    private void OnTrimPreviewError(string message)
    {
        if (_trimEditor is not { } editor) return;
        editor.PreviewFailed = true;
        SetTrimStatus(message, error: true);
    }

    // Runs inside the session's teardown, so it only records what happened. The poll re-enters the still frame.
    private void OnTrimPreviewEnded(TrimPreview session, double lastMs)
    {
        if (_trimEditor is not { } editor) return;
        if (ReferenceEquals(session, editor.OwnSession))
        {
            editor.OwnSession = null;
            UpdateTrimPlayLabel(false);
            // A seek was pressed just before the end: the poll still restarts there.
            if (editor.RestartAt != null) return;
            editor.PlayheadMs = Math.Max(0, Math.Min(editor.SongMs, lastMs));
            editor.StillPending = true;
        }
        else if (ReferenceEquals(session, editor.TrySession))
        {
            editor.TrySession = null;
            editor.StillPending = true;
        }
    }

    private AssetFolderState UpdateTrimButtons(bool enabled, TrimSpec? trim)
    {
        if (_trimButton == null) return AssetFolderState.Absent;
        var video = _currentVideo;
        var visible = video?.Source.AssetKey != null && _currentLevel != null;
        var mp4 = _config.Format == Format.Mp4;
        if (!_trimParentChecked && visible && enabled && (trim != null || mp4 && video!.Resolution.State == ResolveState.Present))
        {
            _trimParentState = _library.TrimParent(video!.Source, out _);
            _trimParentChecked = true;
        }
        var parent = _trimParentChecked ? _trimParentState : AssetFolderState.Absent;
        _trimButton.gameObject.SetActive(visible);
        _trimButton.interactable = enabled && visible && mp4 && _trimOperation == null && _autoSyncCts == null &&
            (trim != null || video!.Resolution.State == ResolveState.Present && parent == AssetFolderState.Verified);
        if (_trimButtonHint != null)
            _trimButtonHint.text = !mp4 ? "Trim needs the MP4 (H.264) download format (Theater settings, Downloads tab)." :
                trim == null && parent != AssetFolderState.Verified
                    ? "Trim needs this video in the library. Use Library or Search to download it." : "Trim video";
        _trimBadge.gameObject.SetActive(trim != null);
        _trimRemoveStatus.gameObject.SetActive(trim != null && _currentLevel != null);
        _trimRemoveStatus.interactable = enabled && _trimOperation == null && _currentLevel != null;
        if (trim != null)
            _trimBadge.text = $"Trimmed: {trim.Keep.Count} parts, {TrimTime(trim.Keep.Sum(r => r.EndMs - r.StartMs))} kept";
        return parent;
    }

    [UIAction("on-trim")]
    private void OnTrim()
    {
        // The ticket first: its flush can rebuild the selection, and the video must be the one it describes.
        if (_config.Format != Format.Mp4 || _trimOperation != null || _autoSyncCts != null ||
            _selectionService.CaptureTrimTicket(true) is not { } ticket || !TicketVideo(ticket, out var video)) return;
        _loggingService.Info($"Open Trim: {video.Source.AssetKey}");
        var parent = _library.TrimParent(video.Source, out var path);
        if (path != null) OpenTrimEditor(ticket, video, path);
        else if (parent == AssetFolderState.Unverifiable) TrimMessage(TrimParentBlocked);
        else if (TrimSpec.EffectiveTrim(video) != null) AskParentDownload(ticket, video, true);
    }

    private void OnMissingTrimAction(VideoConfig video)
    {
        if (_trimOperation != null || _selectionService.CaptureTrimTicket(true) is not { } ticket ||
            !TicketVideo(ticket, out var current) || !ReferenceEquals(current, video) ||
            TrimSpec.EffectiveTrim(video) is not { } stored || ticket.Format != Format.Mp4) return;
        var parent = _library.TrimParent(video.Source, out var path);
        if (parent == AssetFolderState.Unverifiable) { TrimMessage(TrimParentBlocked); return; }
        if (path == null) { AskParentDownload(ticket, video, false); return; }
        StartTrimRender(ticket, video, path, stored.Keep.Select(r => new TrimTarget(r.StartMs, r.EndMs)).ToArray(), null, stored);
    }

    private void AskParentDownload(TrimTicket ticket, VideoConfig video, bool openAfter)
    {
        var key = video.Source.AssetKey!;
        if (_registry.TryGetJob(key, Format.Mp4, out _)) WatchParent();
        else if (openAfter) ShowTrimModal("Editing this trim needs the full video. Download it?", "Download",
            StartParent, "Cancel", HideTrimModal);
        else StartParent();

        void StartParent()
        {
            if (!TrimContext(ticket)) { HideTrimModal(); return; }
            _selectionService.StartParentDownload();
            WatchParent();
        }

        void WatchParent()
        {
            ShowTrimModal("Downloading the full video... 0%", null, null, "Cancel",
                () => _registry.Cancel(key, Format.Mp4));
            StartTrimModalPoll(() =>
            {
                if (!TrimContext(ticket)) { HideTrimModal(); return false; }
                if (_registry.TryGetJob(key, Format.Mp4, out var job))
                {
                    _trimModalText.text = job.Phase == JobPhase.Cancelling ? "Cancelling..." :
                        $"Downloading the full video... {job.Progress:P0}";
                    _trimModalCancel.interactable = job.Phase != JobPhase.Cancelling;
                    return true;
                }
                var state = _library.TrimParent(video.Source, out var path);
                if (path != null)
                {
                    HideTrimModal();
                    if (openAfter) OpenTrimEditor(ticket, video, path);
                }
                else TrimMessage(state == AssetFolderState.Unverifiable ? TrimParentBlocked :
                    _registry.GetLastError(key, Format.Mp4) ?? "Full video download stopped.");
                return false;
            });
        }
    }

    // The video shown now, read after the ticket was taken, and only if it's the one the ticket describes.
    private bool TicketVideo(TrimTicket ticket, out VideoConfig video)
    {
        video = _currentVideo!;
        return _currentVideo != null && _currentVideo.Source.Identity == ticket.Identity;
    }

    private bool TrimContext(TrimTicket ticket) => !_trimDisposed && !_trimInGame && _videoMenuActive &&
        _selectionService.TrimTicketMatches(ticket);

    private void OpenTrimEditor(TrimTicket ticket, VideoConfig video, string parent)
    {
        if (!TrimContext(ticket) || _currentLevel == null || _trimEditor != null) return;
        CancelAutoSync();
        _playbackManager.StopPreview(true);
        EnsureTrimTracks();
        var editor = new Editor(ticket, parent, 1000.0 * _currentLevel.songDuration, TrimSpec.EffectiveTrim(video));
        _trimEditor = editor;
        var mapPath = _videoLoader.GetMapPath(_currentLevel);
        _videoDetailsViewRect.gameObject.SetActive(false);
        _trimView.SetActive(true);
        _trimPlayShown = null;
        _trimHeadTenths = -1;
        SetTrimStatus("Reading the video...");
        RefreshTrimEditor(editor);
        _trimHeadRoutine = _coroutineStarter.StartCoroutine(PollTrimHead(editor));
        ReadTrimEditor(editor, video, mapPath).LogErrors(_loggingService, "Read trim editor");
    }

    private void EnsureTrimTracks()
    {
        if (_songTrack != null && _videoTrack != null) return;
        _songTrack = TrimTrack.Create(_trimSongRow.transform, "Trim song track", reportsDrag: true);
        _songTrack.SetupKnob(2.4f, TrimAmber, 2.4f);
        _songTrack.Down += OnSongTrackDown;
        _songTrack.Drag += OnSongTrackDrag;
        _songTrack.Up += OnSongTrackUp;
        _videoTrack = TrimTrack.Create(_trimVideoRow.transform, "Trim video track", reportsDrag: false);
        _videoTrack.SetupKnob(1.8f, TrimAmber, 0f);
        _videoTrack.Down += OnVideoTrackDown;
    }

    private async Task ReadTrimEditor(Editor editor, VideoConfig video, string? mapPath)
    {
        var token = editor.Lifetime.Token;
        try
        {
            var probe = _trimRenderer.ProbeParent(video.Source, editor.Parent, token);
            var song = Task.Run(() => mapPath == null ? null : MapSongFile.Find(mapPath), token);
            await Task.WhenAll(probe, song).ConfigureAwait(false);
            await TrimMain(() =>
            {
                if (!EditorCurrent(editor)) return;
                editor.ParentProbe = probe.Result;
                editor.Video = probe.Result.Video;
                editor.SongPath = song.Result;
                var opening = editor.Existing == null ? new[] { new TrimPiece(0, editor.Ticket.Offset) }
                    : TrimPlan.FromKeep(editor.Existing.Keep, editor.Ticket.Offset, editor.Ticket.Speed, editor.Video.FrameMs);
                var rebuilt = opening.All(p => p.SongStartMs >= 0 && p.SongStartMs < editor.SongMs)
                    && opening.Zip(opening.Skip(1), (a, b) => b.SongStartMs > a.SongStartMs).All(valid => valid);
                editor.Opening = editor.Pieces = rebuilt ? opening : new[] { new TrimPiece(0, editor.Ticket.Offset) };
                // The playhead starts where the first piece's video kicks in.
                editor.PlayheadMs = Math.Max(0, Math.Min(editor.SongMs, -editor.Pieces[0].OffsetMs / editor.Ticket.Speed));
                SetTrimStatus(!rebuilt && editor.Existing != null && editor.SongMs > 0
                    ? "The saved cuts don't fit this song. Editing starts from one piece."
                    : editor.SongMs <= 0 ? "The map's song length is unavailable."
                    : editor.SongPath == null ? "Auto needs the map's song file." : "");
                RefreshTrimEditor(editor);
                EnterTrimStill(editor);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            _loggingService.Info($"Trim open failed: {e.Message}");
            await TrimMain(() =>
            {
                if (!EditorCurrent(editor)) return;
                CloseTrimEditor(refresh: true);
                TrimMessage(e.Message);
            }).ConfigureAwait(false);
        }
    }

    private bool EditorCurrent(Editor editor) => ReferenceEquals(_trimEditor, editor) && TrimContext(editor.Ticket);

    private void CloseTrimEditor(bool refresh)
    {
        var editor = _trimEditor;
        if (editor == null) return;
        _trimEditor = null;
        HideTrimPlans();
        _songTrack?.CancelPress();
        editor.Lifetime.Cancel();
        editor.Lifetime.Dispose();
        SyncAnalyzer.ClearEnvelopeCache();
        _playbackManager.StopTrimPreview(reprepare: !_trimInGame && !_trimDisposed);
        if (_trimHeadRoutine != null) _coroutineStarter.StopCoroutine(_trimHeadRoutine);
        _trimHeadRoutine = null;
        ClearTimeline();
        if (_trimView != null) _trimView.SetActive(false);
        if (refresh && _videoMenuActive) SetupVideoDetails();
    }

    private void CancelTrim(string reason)
    {
        if (_trimOperation is { Committed: false } operation)
        {
            operation.Progress.CancelReason = reason;
            operation.Cancellation.Cancel();
        }
        HideTrimModal();
        CloseTrimEditor(refresh: false);
    }

    [UIAction("on-trim-back")]
    private void OnTrimBack()
    {
        _loggingService.Info("Close Trim editor");
        CloseTrimEditor(refresh: true);
    }

    private static Task TrimMain(Action action) => UnityMainThreadTaskScheduler.Factory.StartNew(action);

    // The status stays until the next action replaces it. Errors are red; amber is the playhead's colour.
    private void SetTrimStatus(string text, bool error = false)
    {
        if (_trimEditor is { } editor)
        {
            editor.Status = text;
            editor.StatusError = error;
        }
        RenderTrimStatus();
    }

    private void RenderTrimStatus()
    {
        if (_trimEditor is not { } editor || _trimStatus == null) return;
        var status = editor.Validation ?? editor.Status;
        var error = editor.Validation != null || editor.StatusError;
        var shown = string.IsNullOrEmpty(status) ? "" : error ? $"<color=#E65A5A>{status}</color>" : status;
        if (TrimReady(editor))
        {
            var kept = editor.Validation == null ? TrimTime(editor.Targets.Sum(r => r.End - r.Start)) : "—";
            var keeps = $"keeps {kept} of {TrimTime(editor.Video!.EndMs)} for a {TrimTime(editor.SongMs)} song";
            shown = shown.Length == 0 ? "K" + keeps.Substring(1) : $"{shown} · {keeps}";
        }
        _trimStatus.color = Color.white;
        _trimStatus.text = shown;
    }

    private static bool TrimReady(Editor editor) => editor.Video != null && editor.SongMs > 0;

    // Enablement (brief §7): ready = probed with a song length; canEdit = ready, no analysis and no render; the
    // transport also needs a valid plan.
    private void RefreshTrimEditor(Editor editor)
    {
        var ready = TrimReady(editor);
        var rendering = _trimOperation != null;
        var canEdit = ready && !editor.Analyzing && !rendering;
        var cuts = Math.Max(0, editor.Pieces.Length - 1);
        var hasCut = ready && cuts > 0;
        editor.Selected = hasCut ? Math.Max(1, Math.Min(cuts, editor.Selected)) : 0;
        var activeCut = canEdit && hasCut;
        editor.Validation = ready ? TrimPlan.ToTargets(editor.Pieces, editor.SongMs, editor.Video!.FirstMs,
            editor.Video.EndMs, editor.Ticket.Speed, out editor.Targets) : null;
        var validPlan = ready && editor.Validation == null;
        var transport = canEdit && validPlan;
        if (hasCut)
        {
            var piece = editor.Pieces[editor.Selected];
            var previousEnd = piece.SongStartMs * editor.Ticket.Speed + editor.Pieces[editor.Selected - 1].OffsetMs;
            var nextStart = piece.SongStartMs * editor.Ticket.Speed + piece.OffsetMs;
            _trimCutDescription.text = $"Cut {editor.Selected} of {cuts} · video plays to {TrimTime(previousEnd, true)}, then jumps to {TrimTime(nextStart, true)}";
            _trimNudgeValue.text = editor.JumpMode ? TrimTime(nextStart, true) : TrimTime(piece.SongStartMs, true);
        }
        else
        {
            _trimCutDescription.text = ready ? "No cuts. Use Auto, or Add cut at the playhead." : "";
            _trimNudgeValue.text = "—";
        }
        _trimBack5.interactable = _trimPlay.interactable = _trimForward5.interactable = transport;
        _trimGoCut.interactable = transport && editor.Selected > 0;
        _trimPrev.interactable = activeCut && editor.Selected > 1;
        _trimNext.interactable = activeCut && editor.Selected < cuts;
        _trimModeCut.interactable = _trimModeJump.interactable = activeCut;
        SetTrimButtonLabel(_trimModeCut, editor.JumpMode ? "Cut" : "<color=#00BEFF>Cut</color>");
        SetTrimButtonLabel(_trimModeJump, editor.JumpMode ? "<color=#00BEFF>Jump</color>" : "Jump");
        foreach (var nudge in _trimNudges) nudge.interactable = activeCut;
        _trimAuto.interactable = canEdit && editor.SongPath != null;
        var autoHint = _trimAuto.GetComponent<HoverHint>();
        if (autoHint != null) autoHint.text = editor.SongPath == null
            ? "Auto needs the map's song file." : "Find cuts by matching the song to the full video.";
        _trimResults.interactable = canEdit && editor.Plans.Count >= 2;
        _trimAlign.interactable = activeCut && editor.SongPath != null;
        _trimAdd.interactable = canEdit && editor.Pieces.Length < TrimRanges.MaxPieces;
        _trimDelete.interactable = activeCut;
        _trimReset.interactable = canEdit;
        _trimConfirm.interactable = canEdit && validPlan;
        _trimRemove.gameObject.SetActive(editor.Existing != null);
        _trimRemove.interactable = canEdit;
        _trimSongLength.text = ready ? TrimTime(editor.SongMs) : " ";
        _trimVideoLength.text = ready ? TrimTime(editor.Video!.EndMs) : " ";
        var kept = validPlan ? editor.Targets.Sum(r => r.End - r.Start) : 0;
        _trimHint.text = validPlan
            ? $"Confirm renders a new {TrimTime(kept)} video. The original stays in the library until you delete it." : " ";
        RenderTrimStatus();
        RedrawTimeline(editor);
        RefreshTrimPlanButtons();
        _trimHeadTenths = -1;
        UpdateTrimHead(editor);
    }

    private static void SetTrimButtonLabel(Button button, string label)
    {
        var text = button.GetComponentInChildren<TextMeshProUGUI>(true);
        if (text != null && text.text != label) text.text = label;
    }

    private void UpdateTrimPlayLabel(bool playing)
    {
        if (_trimPlayShown == playing || _trimPlay == null) return;
        _trimPlayShown = playing;
        SetTrimButtonLabel(_trimPlay, playing ? "Pause" : "Play");
    }

    private bool CanEditTrim(out Editor editor)
    {
        editor = _trimEditor!;
        return editor is { Video: not null, SongMs: > 0, Analyzing: false } && _trimOperation == null && EditorCurrent(editor);
    }

    private bool CanPlayTrim(out Editor editor) => CanEditTrim(out editor) && editor.Validation == null;

    // Playing: the editor's own session is active and its song clock has started.
    private bool TrimPlaying(Editor editor) => editor.OwnSession is { } session &&
        ReferenceEquals(_playbackManager.ActiveTrimPreview, session) && _playbackManager.TrimPreviewSongMs.HasValue;

    // Playing, or starting to play (loading the song clip).
    private bool TrimPlaybackActive(Editor editor) => editor.OwnSession is { } session &&
        ReferenceEquals(_playbackManager.ActiveTrimPreview, session) &&
        (_playbackManager.IsPreviewPlaying || _playbackManager.TrimPreviewSongMs.HasValue);

    private static bool TrimAtEnd(Editor editor) => editor.PlayheadMs >= editor.SongMs - 500;

    private double TrimSongNow(Editor editor) =>
        TrimPlaying(editor) && editor.RestartAt == null && _playbackManager.TrimPreviewSongMs is { } songMs
            ? Math.Max(0, Math.Min(editor.SongMs, songMs)) : editor.PlayheadMs;

    // Shows the frame at the playhead, paused, with the editor's plan.
    private void EnterTrimStill(Editor editor)
    {
        if (!EditorCurrent(editor) || !TrimReady(editor)) return;
        editor.RestartAt = null;
        editor.StillPending = false;
        editor.PreviewFailed = false;
        if (editor.TrySession != null)
        {
            editor.TrySession = null;
            RedrawTimeline(editor);
        }
        var session = editor.OwnSession;
        if (session == null || !ReferenceEquals(_playbackManager.ActiveTrimPreview, session) ||
            !ReferenceEquals(session.Pieces, editor.Pieces))
        {
            session = new TrimPreview(editor.Parent, editor.Pieces, (float)(editor.PlayheadMs / 1000), null,
                editor.Lifetime.Token);
            editor.OwnSession = session;
        }
        _playbackManager.ShowTrimFrame(session, editor.PlayheadMs);
        UpdateTrimPlayLabel(false);
        UpdateTrimHead(editor);
    }

    private void PlayTrim(Editor editor)
    {
        if (!EditorCurrent(editor) || !TrimReady(editor) || editor.Validation != null) return;
        editor.RestartAt = null;
        editor.StillPending = false;
        editor.PreviewFailed = false;
        editor.TrySession = null;
        var session = new TrimPreview(editor.Parent, editor.Pieces, (float)(editor.PlayheadMs / 1000),
            (float)(editor.SongMs / 1000 - 0.05), editor.Lifetime.Token);
        editor.OwnSession = session;
        _loggingService.Info(FormattableString.Invariant($"Trim play from {editor.PlayheadMs / 1000:F1} s"));
        _playbackManager.StartTrimPreview(session).LogErrors(_loggingService, "Trim play");
    }

    // Stops the song and keeps the frame at the last song time. The parent stays loaded.
    private void PauseTrim(Editor editor)
    {
        if (!TrimPlaybackActive(editor) || editor.OwnSession is not { } session) return;
        editor.PlayheadMs = TrimSongNow(editor);
        editor.RestartAt = null;
        _loggingService.Info(FormattableString.Invariant($"Trim pause at {editor.PlayheadMs / 1000:F1} s"));
        _playbackManager.ShowTrimFrame(session, editor.PlayheadMs);
        UpdateTrimPlayLabel(false);
    }

    // A seek: a coalesced restart while playing (so repeated presses don't reload the parent each time), else the frame.
    private void SeekTrim(Editor editor)
    {
        if (TrimPlaybackActive(editor) || editor.RestartAt != null) editor.RestartAt = Time.realtimeSinceStartup + 0.3f;
        else EnterTrimStill(editor);
        _trimHeadTenths = -1;
        UpdateTrimHead(editor);
    }

    private void DropTrimPress(Editor editor)
    {
        _songTrack?.CancelPress();
        editor.DragFraction = null;
    }

    // Before an edit: drop any press, and take the playhead from the song clock if the editor is playing.
    private void StopTrimForEdit(Editor editor)
    {
        DropTrimPress(editor);
        if (TrimPlaying(editor)) editor.PlayheadMs = TrimSongNow(editor);
        editor.RestartAt = null;
    }

    // Auto, Align and a render: end any Try, drop any press and pause playback.
    private void PauseTrimForOperation(Editor editor)
    {
        if (editor.TrySession != null) EnterTrimStill(editor);
        DropTrimPress(editor);
        editor.RestartAt = null;
        PauseTrim(editor);
    }

    // A plan or selection change: stop playback (keeping the playhead), redraw, and show the still frame with the plan.
    private void ChangeTrimPlan(Editor editor, TrimPiece[] pieces, int selected, double? playhead = null)
    {
        StopTrimForEdit(editor);
        if (playhead is { } at) editor.PlayheadMs = at;
        editor.Pieces = pieces;
        editor.Selected = selected;
        RefreshTrimEditor(editor);
        EnterTrimStill(editor);
    }

    [UIAction("on-trim-play")]
    private void OnTrimPlay()
    {
        if (!CanPlayTrim(out var editor)) return;
        // While the song clip is still loading, the button still reads Play: ignore a second press.
        if (TrimPlaying(editor)) PauseTrim(editor);
        else if (!TrimPlaybackActive(editor))
        {
            // Play at the end starts over. A seek to the end doesn't.
            if (TrimAtEnd(editor)) editor.PlayheadMs = 0;
            PlayTrim(editor);
        }
    }

    [UIAction("on-trim-back5")] private void OnTrimBack5() => StepTrimPlayhead(-5000);
    [UIAction("on-trim-forward5")] private void OnTrimForward5() => StepTrimPlayhead(5000);

    private void StepTrimPlayhead(double step)
    {
        if (!CanPlayTrim(out var editor)) return;
        editor.PlayheadMs = Math.Max(0, Math.Min(editor.SongMs, TrimSongNow(editor) + step));
        _loggingService.Info(FormattableString.Invariant($"Trim playhead {step / 1000:+0;-0} s to {editor.PlayheadMs / 1000:F1} s"));
        SeekTrim(editor);
    }

    [UIAction("on-trim-go-cut")]
    private void OnTrimGoToCut()
    {
        if (!CanPlayTrim(out var editor) || editor.Selected == 0) return;
        editor.PlayheadMs = Math.Max(0, editor.Pieces[editor.Selected].SongStartMs - 5000);
        PlayTrim(editor);
    }

    private void OnSongTrackDown(float fraction)
    {
        if (!CanPlayTrim(out var editor))
        {
            _songTrack?.CancelPress();
            return;
        }
        editor.PlayheadMs = fraction * editor.SongMs;
        editor.DragFraction = fraction;
    }

    private void OnSongTrackDrag(float fraction)
    {
        if (!CanPlayTrim(out var editor))
        {
            _songTrack?.CancelPress();
            return;
        }
        editor.DragFraction = fraction;
    }

    private void OnSongTrackUp(float fraction)
    {
        if (_trimEditor is { } current) current.DragFraction = null;
        if (!CanPlayTrim(out var editor)) return;
        editor.PlayheadMs = fraction * editor.SongMs;
        _loggingService.Info(FormattableString.Invariant($"Trim seek to {editor.PlayheadMs / 1000:F1} s"));
        SeekTrim(editor);
    }

    // A tap on the video bar sets the selected cut's jump: after the cut, the video continues from the tapped time.
    private void OnVideoTrackDown(float fraction)
    {
        if (!CanEditTrim(out var editor)) return;
        if (editor.Selected == 0)
        {
            SetTrimStatus("Add a cut first.");
            return;
        }
        var index = editor.Selected;
        var piece = editor.Pieces[index];
        var offset = Math.Round((fraction * editor.Video!.EndMs - piece.SongStartMs * editor.Ticket.Speed) / 10) * 10;
        offset = Math.Max(offset, editor.Pieces[index - 1].OffsetMs);
        if (index + 1 < editor.Pieces.Length) offset = Math.Min(offset, editor.Pieces[index + 1].OffsetMs);
        _loggingService.Info(FormattableString.Invariant($"Trim jump {index} set from the video bar: {offset:F0} ms"));
        var pieces = (TrimPiece[])editor.Pieces.Clone();
        pieces[index] = new TrimPiece(piece.SongStartMs, offset);
        SetTrimStatus("");
        ChangeTrimPlan(editor, pieces, index);
    }

    private const string CutSpacing = "Cuts must be at least one second apart and one second from the song start and end.";

    [UIAction("on-trim-nudge-0")] private void OnTrimNudge0() => NudgeTrim(TrimNudgeSteps[0]);
    [UIAction("on-trim-nudge-1")] private void OnTrimNudge1() => NudgeTrim(TrimNudgeSteps[1]);
    [UIAction("on-trim-nudge-2")] private void OnTrimNudge2() => NudgeTrim(TrimNudgeSteps[2]);
    [UIAction("on-trim-nudge-3")] private void OnTrimNudge3() => NudgeTrim(TrimNudgeSteps[3]);
    [UIAction("on-trim-nudge-4")] private void OnTrimNudge4() => NudgeTrim(TrimNudgeSteps[4]);
    [UIAction("on-trim-nudge-5")] private void OnTrimNudge5() => NudgeTrim(TrimNudgeSteps[5]);
    [UIAction("on-trim-nudge-6")] private void OnTrimNudge6() => NudgeTrim(TrimNudgeSteps[6]);
    [UIAction("on-trim-nudge-7")] private void OnTrimNudge7() => NudgeTrim(TrimNudgeSteps[7]);

    [UIAction("on-trim-mode-cut")] private void OnTrimModeCut() => SetTrimNudgeMode(jump: false);
    [UIAction("on-trim-mode-jump")] private void OnTrimModeJump() => SetTrimNudgeMode(jump: true);

    private void SetTrimNudgeMode(bool jump)
    {
        if (!CanEditTrim(out var editor) || editor.Selected == 0 || editor.JumpMode == jump) return;
        editor.JumpMode = jump;
        RefreshTrimEditor(editor);
    }

    private void NudgeTrim(int step)
    {
        if (!CanEditTrim(out var editor) || editor.Selected == 0) return;
        var jump = editor.JumpMode;
        var index = editor.Selected;
        var pieces = (TrimPiece[])editor.Pieces.Clone();
        var piece = pieces[index];
        _loggingService.Info($"Trim {(jump ? "jump" : "cut")} {index}: {step:+0;-0} ms");
        var cut = piece.SongStartMs + (jump ? 0 : step);
        var offset = piece.OffsetMs + (jump ? step : 0);
        var end = index + 1 < pieces.Length ? pieces[index + 1].SongStartMs : editor.SongMs;
        if (!jump && (cut - pieces[index - 1].SongStartMs < 1000 || end - cut < 1000))
        {
            SetTrimStatus(CutSpacing, error: true);
            return;
        }
        if (offset < pieces[index - 1].OffsetMs || index + 1 < pieces.Length && offset > pieces[index + 1].OffsetMs)
        {
            SetTrimStatus(TrimPlan.Backward, error: true);
            return;
        }
        pieces[index] = new TrimPiece(cut, offset);
        SetTrimStatus("");
        ChangeTrimPlan(editor, pieces, index);
    }

    [UIAction("on-trim-prev")] private void OnTrimPrevious() => SelectTrimCut(-1);
    [UIAction("on-trim-next")] private void OnTrimNext() => SelectTrimCut(1);

    private void SelectTrimCut(int step)
    {
        if (!CanEditTrim(out var editor) || editor.Selected == 0) return;
        var selected = Math.Max(1, Math.Min(editor.Pieces.Length - 1, editor.Selected + step));
        if (selected == editor.Selected) return;
        _loggingService.Info($"Select trim cut {selected}");
        SetTrimStatus("");
        ChangeTrimPlan(editor, editor.Pieces, selected);
    }

    [UIAction("on-trim-add")]
    private void OnTrimAdd()
    {
        if (!CanEditTrim(out var editor) || editor.Pieces.Length >= TrimRanges.MaxPieces) return;
        _loggingService.Info("Add trim cut");
        var cut = Math.Round(TrimSongNow(editor));
        var index = PieceAt(editor.Pieces, cut);
        var start = editor.Pieces[index];
        var next = index + 1 < editor.Pieces.Length ? editor.Pieces[index + 1].SongStartMs : editor.SongMs;
        if (cut - start.SongStartMs < 1000 || next - cut < 1000)
        {
            SetTrimStatus(CutSpacing, error: true);
            return;
        }
        var pieces = editor.Pieces.Take(index + 1).Concat(new[] { new TrimPiece(cut, start.OffsetMs) })
            .Concat(editor.Pieces.Skip(index + 1)).ToArray();
        SetTrimStatus(TrimAddCutHint);
        // Exactly on the rounded cut, so the still frame and the video knob show the new piece and follow its jump.
        ChangeTrimPlan(editor, pieces, index + 1, cut);
    }

    [UIAction("on-trim-delete")]
    private void OnTrimDelete()
    {
        if (!CanEditTrim(out var editor) || editor.Selected == 0) return;
        _loggingService.Info($"Delete trim cut {editor.Selected}");
        SetTrimStatus("");
        ChangeTrimPlan(editor, editor.Pieces.Where((_, index) => index != editor.Selected).ToArray(), editor.Selected);
    }

    [UIAction("on-trim-reset")]
    private void OnTrimReset()
    {
        if (!CanEditTrim(out var editor)) return;
        _loggingService.Info("Reset trim plan");
        SetTrimStatus("");
        ChangeTrimPlan(editor, editor.Opening, 0);
    }

    [UIAction("on-trim-auto")]
    private void OnTrimAuto()
    {
        if (!CanEditTrim(out var editor) || editor.SongPath == null) return;
        _loggingService.Info("Auto trim started");
        PauseTrimForOperation(editor);
        editor.Plans.Clear();
        editor.Analyzing = true;
        SetTrimStatus("Finding cuts...");
        RefreshTrimEditor(editor);
        RunTrimAuto(editor, editor.SongPath).LogErrors(_loggingService, "Auto trim");
    }

    private async Task RunTrimAuto(Editor editor, string song)
    {
        try
        {
            var result = await AutoTrim.AnalyzeAsync(TrimFfmpeg.BuiltIn, song, editor.Parent,
                editor.Ticket.Speed, editor.Lifetime.Token, useCache: true).ConfigureAwait(false);
            var alignments = string.Join(", ", result.Alignments.Select(a => $"{a.OffsetMs:F2} ms ({a.Slices} slices)"));
            var cuts = string.Join(", ", result.Cuts.Select(c => $"{c.SongMs:F0} ms, {c.Score:F3}, plateau {c.PlateauMs:F0} ms"));
            var plans = string.Join(", ", result.Plans.Select(p =>
                $"cut {p.ChangedCut} at {p.Pieces[p.ChangedCut].SongStartMs:F0} ms {p.Score:F3} {p.Tag}"));
            _loggingService.Info($"Auto trim: {result.Confidence}, alignments [{alignments}], cuts [{cuts}], plans [{plans}], {result.TotalMs} ms");
            await TrimMain(() =>
            {
                if (!EditorCurrent(editor)) return;
                editor.Analyzing = false;
                if (result.Pieces == null)
                {
                    SetTrimStatus(result.Confidence == SyncConfidence.None ? "Auto couldn't match this song to the video." :
                        "Auto couldn't find a valid trim plan.", error: true);
                    RefreshTrimEditor(editor);
                }
                else if (TrimPlan.ToTargets(result.Pieces, editor.SongMs, editor.Video!.FirstMs, editor.Video.EndMs,
                    editor.Ticket.Speed, out _) == null)
                {
                    editor.Plans = result.Plans.ToList();
                    SetTrimStatus(result.Cuts.Count == 0 ? "No cuts found: the song plays the video straight through." :
                        $"Auto found {result.Cuts.Count} {(result.Cuts.Count == 1 ? "cut" : "cuts")} ({(result.Confidence == SyncConfidence.Strong ? "sure" : "unsure")})");
                    ChangeTrimPlan(editor, result.Pieces, editor.Plans.Count > 0 ? editor.Plans[0].ChangedCut : 0);
                    // The user's call: with more than one plan, the ranked plans open by themselves.
                    if (editor.Plans.Count >= 2) ShowTrimPlans(editor);
                }
                else
                {
                    SetTrimStatus("Auto couldn't find a valid trim plan.", error: true);
                    RefreshTrimEditor(editor);
                }
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { _loggingService.Info("Auto trim cancelled"); }
        catch (Exception e)
        {
            _loggingService.Info($"Auto trim failed: {e.Message}");
            await TrimMain(() =>
            {
                if (!EditorCurrent(editor)) return;
                editor.Analyzing = false;
                RefreshTrimEditor(editor);
                SetTrimStatus(e.Message, error: true);
            }).ConfigureAwait(false);
        }
    }

    [UIAction("on-trim-align")]
    private void OnTrimAlign()
    {
        if (!CanEditTrim(out var editor) || editor.Selected == 0 || editor.SongPath == null) return;
        var index = editor.Selected;
        var piece = editor.Pieces[index];
        _loggingService.Info(FormattableString.Invariant(
            $"Align trim cut {index}: cut {piece.SongStartMs:F0} ms, jump offset {piece.OffsetMs:F0} ms"));
        PauseTrimForOperation(editor);
        editor.Analyzing = true;
        SetTrimStatus("Aligning the cut...");
        RefreshTrimEditor(editor);
        RunTrimAlign(editor, editor.SongPath, editor.Pieces, index).LogErrors(_loggingService, "Align trim");
    }

    private async Task RunTrimAlign(Editor editor, string song, TrimPiece[] pieces, int index)
    {
        try
        {
            var result = await AutoTrim.AlignCutAsync(TrimFfmpeg.BuiltIn, song, editor.Parent, editor.Ticket.Speed,
                pieces, index, editor.Lifetime.Token, useCache: true).ConfigureAwait(false);
            _loggingService.Info(result.Ok
                ? FormattableString.Invariant($"Align trim: cut {result.SongStartMs:F0} ms, jump offset {result.OffsetMs:F0} ms, jump score {result.JumpScore:F3}, cut score {result.CutScore:F3}")
                : FormattableString.Invariant($"Align trim refused: {result.Reason} (jump score {result.JumpScore:F3})"));
            await TrimMain(() =>
            {
                if (!EditorCurrent(editor)) return;
                editor.Analyzing = false;
                var aligned = pieces.ToArray();
                if (result.Ok) aligned[index] = new TrimPiece(result.SongStartMs, result.OffsetMs);
                if (result.Ok && ReferenceEquals(editor.Pieces, pieces) && TrimPlan.ToTargets(aligned, editor.SongMs,
                        editor.Video!.FirstMs, editor.Video.EndMs, editor.Ticket.Speed, out _) == null)
                {
                    var jump = result.SongStartMs * editor.Ticket.Speed + result.OffsetMs;
                    SetTrimStatus($"Aligned: cut at {TrimTime(result.SongStartMs, true)}, video jumps to {TrimTime(jump, true)} " +
                        $"(match {AutoTrim.MatchPercent(result.JumpScore)}%)");
                    ChangeTrimPlan(editor, aligned, index);
                }
                else
                {
                    SetTrimStatus(TrimAlignRefused, error: true);
                    RefreshTrimEditor(editor);
                }
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { _loggingService.Info("Align trim cancelled"); }
        catch (Exception e)
        {
            _loggingService.Info($"Align trim failed: {e.Message}");
            await TrimMain(() =>
            {
                if (!EditorCurrent(editor)) return;
                editor.Analyzing = false;
                RefreshTrimEditor(editor);
                SetTrimStatus(e.Message, error: true);
            }).ConfigureAwait(false);
        }
    }

    [UIAction("on-trim-results")]
    private void OnTrimResults()
    {
        if (!CanEditTrim(out var editor) || editor.Plans.Count < 2) return;
        _loggingService.Info("Open Auto results");
        ShowTrimPlans(editor);
    }

    private void ShowTrimPlans(Editor editor)
    {
        if (editor.Plans.Count < 2 || !EditorCurrent(editor) || _trimPlanRows.Length == 0) return;
        PauseTrim(editor);
        var speed = editor.Ticket.Speed;
        _trimPlansTitle.text = $"Auto found {editor.Plans.Count} plans";
        var shared = editor.Plans.FirstOrDefault(plan => plan.SharedStartMs != null && plan.SharedEndMs != null);
        _trimPlansSubtitle.text = shared != null
            ? $"Both video parts match the song from {TrimTime(shared.SharedStartMs!.Value)} to {TrimTime(shared.SharedEndMs!.Value)}, so the cut could sit anywhere there."
            : " ";
        for (var i = 0; i < _trimPlanRows.Length; i++)
        {
            var row = _trimPlanRows[i];
            row.Row.SetActive(i < editor.Plans.Count);
            if (i >= editor.Plans.Count) continue;
            var plan = editor.Plans[i];
            var piece = plan.Pieces[plan.ChangedCut];
            var before = plan.Pieces[plan.ChangedCut - 1];
            row.Main.text = $"Cut {TrimTime(piece.SongStartMs, true)} -> video {TrimTime(piece.SongStartMs * speed + piece.OffsetMs, true)}";
            row.Note.text = $"keeps video up to {TrimTime(piece.SongStartMs * speed + before.OffsetMs, true)}";
            row.Tag.text = plan.Tag switch
            {
                "SURE" => "<color=#78DC8C>SURE</color>",
                "LIKELY" => "<color=#F0C85A>LIKELY</color>",
                _ => "<color=#A0A8B4>UNSURE</color>"
            };
            row.Match.text = $"match {AutoTrim.MatchPercent(plan.Score)}%";
        }
        RefreshTrimPlanButtons();
        if (_trimPlansOpen) return;
        _trimPlansOpen = true;
        _bsmlParserParams.EmitEvent("show-trim-plans");
    }

    private void RefreshTrimPlanButtons()
    {
        var usable = _trimEditor is { Analyzing: false } editor && TrimReady(editor) && _trimOperation == null;
        foreach (var row in _trimPlanRows)
        {
            row.Try.interactable = usable;
            row.Apply.interactable = usable;
        }
    }

    // Close, CloseTrimEditor and CancelTrim: stop any Try and hide the modal. The editor stays paused.
    private void HideTrimPlans()
    {
        if (!_trimPlansOpen) return;
        _trimPlansOpen = false;
        _bsmlParserParams.EmitEvent("hide-trim-plans");
        if (_trimEditor is { TrySession: not null } editor) EnterTrimStill(editor);
    }

    [UIAction("on-trim-plans-close")] private void OnTrimPlansClose() => HideTrimPlans();
    [UIAction("on-trim-plan-try-0")] private void OnTrimPlanTry0() => TryTrimPlan(0);
    [UIAction("on-trim-plan-try-1")] private void OnTrimPlanTry1() => TryTrimPlan(1);
    [UIAction("on-trim-plan-try-2")] private void OnTrimPlanTry2() => TryTrimPlan(2);
    [UIAction("on-trim-plan-apply-0")] private void OnTrimPlanApply0() => ApplyTrimPlan(0);
    [UIAction("on-trim-plan-apply-1")] private void OnTrimPlanApply1() => ApplyTrimPlan(1);
    [UIAction("on-trim-plan-apply-2")] private void OnTrimPlanApply2() => ApplyTrimPlan(2);

    private bool TrimPlanUsable(int index, out Editor editor, out TrimPlanOption plan)
    {
        editor = _trimEditor!;
        plan = null!;
        if (!_trimPlansOpen || editor == null || !EditorCurrent(editor) || !TrimReady(editor) || editor.Analyzing ||
            _trimOperation != null || index >= editor.Plans.Count) return false;
        plan = editor.Plans[index];
        return true;
    }

    // Plays the plan from 5 s before its cut to 5 s after, in a separate session. The editor's plan and playhead stay.
    private void TryTrimPlan(int index)
    {
        if (!TrimPlanUsable(index, out var editor, out var plan)) return;
        var cut = plan.Pieces[plan.ChangedCut].SongStartMs;
        var start = Math.Max(0, cut - 5000);
        var stop = Math.Min(editor.SongMs, cut + 5000);
        _loggingService.Info(FormattableString.Invariant($"Try trim plan {index + 1}: {start / 1000:F1}–{stop / 1000:F1} s"));
        DropTrimPress(editor);
        editor.RestartAt = null;
        editor.OwnSession = null;
        var session = new TrimPreview(editor.Parent, plan.Pieces, (float)(start / 1000), (float)(stop / 1000),
            editor.Lifetime.Token);
        editor.TrySession = session;
        editor.TryCut = plan.ChangedCut;
        RedrawTimeline(editor);
        UpdateTrimPlayLabel(false);
        _playbackManager.StartTrimPreview(session).LogErrors(_loggingService, "Try trim plan");
    }

    private void ApplyTrimPlan(int index)
    {
        if (!TrimPlanUsable(index, out var editor, out var plan)) return;
        _loggingService.Info($"Apply trim plan {index + 1}: cut {plan.ChangedCut} at {plan.Pieces[plan.ChangedCut].SongStartMs:F0} ms");
        // The still frame below replaces any running Try.
        editor.TrySession = null;
        _trimPlansOpen = false;
        _bsmlParserParams.EmitEvent("hide-trim-plans");
        editor.PlayheadMs = Math.Max(0, plan.Pieces[plan.ChangedCut].SongStartMs - 5000);
        SetTrimStatus("");
        ChangeTrimPlan(editor, plan.Pieces.ToArray(), plan.ChangedCut);
    }

    [UIAction("on-trim-remove")]
    private void OnTrimRemove()
    {
        if (_trimOperation != null || _selectionService.CaptureTrimTicket(true) is not { } ticket ||
            !TicketVideo(ticket, out var video) || TrimSpec.EffectiveTrim(video) == null) return;
        var parent = _library.TrimParent(video.Source, out _) == AssetFolderState.Verified;
        ShowTrimModal(parent ? "Remove the trim? The map goes back to the full video." :
            "Remove the trim? The map goes back to the full video, which needs downloading again.",
            "Remove", () =>
            {
                _loggingService.Info($"Remove trim: {video.Source.AssetKey}");
                HideTrimModal();
                if (!TrimContext(ticket)) return;
                _trimWriting = true;
                try
                {
                    var removed = _selectionService.RemoveTrim(ticket, out var error);
                    if (removed)
                    {
                        _loggingService.Info("Trim removed");
                        CloseTrimEditor(refresh: true);
                    }
                    if (error != null) TrimMessage(error);
                }
                finally { _trimWriting = false; }
            }, "Cancel", HideTrimModal);
    }

    [UIAction("on-trim-confirm")]
    private void OnTrimConfirm()
    {
        if (!CanEditTrim(out var editor) || editor.Validation != null || _currentVideo is not { } video) return;
        if (editor.Existing != null && editor.Pieces.SequenceEqual(editor.Opening))
        {
            _loggingService.Info("Confirm unchanged trim");
            CloseTrimEditor(refresh: true);
            return;
        }
        // The stored offset is an integer. Plan with that same integer, so the snapped ranges and the config agree.
        var pieces = editor.Pieces.ToArray();
        pieces[0] = new TrimPiece(pieces[0].SongStartMs, Math.Round(pieces[0].OffsetMs, MidpointRounding.AwayFromZero));
        StartTrimRender(editor.Ticket, video, editor.Parent, editor.Targets, pieces, null, editor.ParentProbe);
    }
    private void StartTrimRender(TrimTicket ticket, VideoConfig video, string path, TrimTarget[] targets,
        TrimPiece[]? pieces, TrimSpec? stored, ParentProbe? parentProbe = null)
    {
        if (_trimOperation != null || !TrimContext(ticket)) return;
        _loggingService.Info(stored == null ? "Confirm trim" : "Repair trim");
        if (_trimEditor is { } editor) PauseTrimForOperation(editor);
        else _playbackManager.StopTrimPreview();
        var operation = new RenderOperation();
        _trimOperation = operation;
        if (_trimEditor != null) RefreshTrimEditor(_trimEditor);
        ShowTrimModal("Rendering trimmed video... 0%", null, null, "Cancel", () => CancelRender(operation));
        RenderTrim(ticket, video, path, targets, pieces, stored, operation, parentProbe).LogErrors(_loggingService, "Trim render");
    }

    private static void CancelRender(RenderOperation operation)
    {
        if (operation.Committed) return;
        operation.Progress.CancelReason = "Cancel pressed";
        operation.Cancellation.Cancel();
    }

    private async Task RenderTrim(TrimTicket ticket, VideoConfig video, string path, TrimTarget[] targets,
        TrimPiece[]? pieces, TrimSpec? stored, RenderOperation operation, ParentProbe? parentProbe)
    {
        var token = operation.Cancellation.Token;
        var source = video.Source;
        var metadata = new AssetMetadata(video.title, video.author, video.duration);
        try
        {
            Task<string?>? render = null;
            await TrimMain(() =>
            {
                token.ThrowIfCancellationRequested();
                if (!TrimContext(ticket))
                {
                    operation.Progress.CancelReason = "selection changed";
                    throw new OperationCanceledException();
                }
                StartTrimProgress(() => $"Rendering trimmed video... {operation.Progress.Fraction:P0}");
                operation.Rendering = true;
                render = _trimRenderer.RenderAsync(source, metadata, path, targets, pieces, stored,
                    _trimEditor?.SongMs ?? 0, operation.Progress, ticket.Speed, Commit, token, parentProbe);
            }).ConfigureAwait(false);
            var notice = await render!.ConfigureAwait(false);
            if (notice == null) await Task.Delay(1000).ConfigureAwait(false);
            await TrimMain(() =>
            {
                if (!ReferenceEquals(_trimOperation, operation) || !_videoMenuActive || _trimDisposed || !_trimModalOpen) return;
                if (notice == null) HideTrimModal(); else TrimMessage(notice);
                CloseTrimEditor(refresh: true);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (!operation.Rendering) _loggingService.Info($"Trim render cancelled ({operation.Progress.CancelReason})");
            await TrimMain(() =>
            {
                if (ReferenceEquals(_trimOperation, operation)) HideTrimModal();
            }).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            _loggingService.Info($"Trim operation failed: {e.Message}");
            await TrimMain(() =>
            {
                if (ReferenceEquals(_trimOperation, operation) && _videoMenuActive && !_trimDisposed && !token.IsCancellationRequested)
                    TrimMessage(e.Message);
            }).ConfigureAwait(false);
        }
        finally
        {
            await TrimMain(() =>
            {
                if (!ReferenceEquals(_trimOperation, operation)) return;
                _trimOperation = null;
                if (_trimDisposed || !_videoMenuActive) return;
                if (_trimEditor != null) RefreshTrimEditor(_trimEditor);
                else
                {
                    if (_currentVideo != null) UpdateStatusText(_currentVideo);
                    // The commit's refresh ran while the operation was still set, which kept Auto sync disabled.
                    UpdateAutoSyncButton();
                }
            }).ConfigureAwait(false);
            operation.Cancellation.Dispose();
        }

        string? Commit(string key, TrimSpec spec)
        {
            if (!TrimContext(ticket))
            {
                operation.Progress.CancelReason = "selection changed";
                throw new OperationCanceledException();
            }

            _trimWriting = true;
            try
            {
                string? notice = null;
                if (stored != null)
                {
                    try { _selectionService.RefreshTrimRepair(key); }
                    catch (Exception e)
                    {
                        _loggingService.Error(e);
                        notice = "Trim restored, but Theater couldn't refresh this map. See the log.";
                    }
                }
                else if (!_selectionService.ApplyTrim(ticket, spec, checked((int)pieces![0].OffsetMs), out notice))
                    throw new SyncException(notice ?? "Couldn't save the trimmed video.");
                operation.Committed = true;
                StopTrimModalPoll();
                ShowTrimModal("Done", null, null, null, null);
                return notice;
            }
            finally { _trimWriting = false; }
        }
    }

    private bool _trimModalOpen;
    private Coroutine? _trimModalRoutine;
    private Action? _trimPrimaryAction;
    private Action? _trimCancelAction;

    private void ShowTrimModal(string text, string? primary, Action? primaryAction, string? cancel,
        Action? cancelAction)
    {
        if (_trimDisposed || !_videoMenuActive) return;
        _trimModalText.text = text;
        _trimPrimaryAction = primaryAction;
        _trimCancelAction = cancelAction;
        SetModalButton(_trimModalPrimary, primary);
        SetModalButton(_trimModalCancel, cancel);
        if (_trimModalOpen) return;
        _trimModalOpen = true;
        _bsmlParserParams.EmitEvent("show-trim-modal");
    }

    private static void SetModalButton(Button button, string? label)
    {
        button.gameObject.SetActive(label != null);
        button.interactable = label != null;
        if (label != null) button.GetComponentInChildren<TextMeshProUGUI>(true).text = label;
    }

    private void TrimMessage(string text)
    {
        StopTrimModalPoll();
        ShowTrimModal(text, "OK", HideTrimModal, null, null);
    }

    private void HideTrimModal()
    {
        StopTrimModalPoll();
        if (!_trimModalOpen) return;
        _trimModalOpen = false;
        _trimPrimaryAction = _trimCancelAction = null;
        if (_trimModalText != null) _bsmlParserParams.EmitEvent("hide-trim-modal");
    }

    [UIAction("on-trim-modal-primary")] private void TrimModalPrimary() => _trimPrimaryAction?.Invoke();
    [UIAction("on-trim-modal-cancel")] private void TrimModalCancel() => _trimCancelAction?.Invoke();

    private void StartTrimProgress(Func<string> text) => StartTrimModalPoll(() =>
    {
        _trimModalText.text = text();
        return true;
    });

    private void StartTrimModalPoll(Func<bool> update)
    {
        StopTrimModalPoll();
        _trimModalRoutine = _coroutineStarter.StartCoroutine(PollTrimModal(update));
    }

    private IEnumerator PollTrimModal(Func<bool> update)
    {
        var wait = new WaitForSecondsRealtime(0.25f);
        while (_trimModalOpen)
        {
            yield return wait;
            if (!update()) break;
        }
        _trimModalRoutine = null;
    }

    private void StopTrimModalPoll()
    {
        if (_trimModalRoutine != null) _coroutineStarter.StopCoroutine(_trimModalRoutine);
        _trimModalRoutine = null;
    }

    private Coroutine? _trimHeadRoutine;

    private static string TrimTime(double ms, bool precision = false)
    {
        var seconds = Math.Abs(ms) / 1000;
        if (precision) seconds = Math.Round(seconds, 2);
        return (ms < 0 ? "−" : "") + $"{(int)(seconds / 60)}:" +
            (precision ? (seconds % 60).ToString("00.00") : ((int)seconds % 60).ToString("00"));
    }

    // m:ss.t, for the playhead
    private static string TrimClock(double ms)
    {
        var tenths = (long)Math.Floor(Math.Max(0, ms) / 100);
        return $"{tenths / 600}:{tenths % 600 / 10:00}.{tenths % 10}";
    }

    private static int PieceAt(IReadOnlyList<TrimPiece> pieces, double time)
    {
        var index = 0;
        while (index + 1 < pieces.Count && pieces[index + 1].SongStartMs <= time) index++;
        return index;
    }

    private void ClearTimeline()
    {
        _songTrack?.Clear();
        _videoTrack?.Clear();
        _songTrack?.HideKnob();
        _videoTrack?.HideKnob();
    }

    // Redraws on plan and selection changes. The displayed plan is the editor's, or the Try's during a Try.
    private void RedrawTimeline(Editor editor)
    {
        if (_songTrack == null || _videoTrack == null) return;
        if (!TrimReady(editor))
        {
            ClearTimeline();
            editor.DrawnPieces = null;
            return;
        }
        var pieces = editor.TrySession?.Pieces ?? editor.Pieces;
        var selected = editor.TrySession != null ? editor.TryCut : editor.Selected;
        var valid = editor.Validation == null;
        if (ReferenceEquals(editor.DrawnPieces, pieces) && editor.DrawnCut == selected && editor.DrawnValid == valid) return;
        editor.DrawnPieces = pieces;
        editor.DrawnCut = selected;
        editor.DrawnValid = valid;
        var video = editor.Video!;
        var speed = editor.Ticket.Speed;
        var targets = TrimPlan.ToTargets(pieces, editor.SongMs, video.FirstMs, video.EndMs, speed, out var ranges) == null
            ? ranges : null;

        _songTrack.Clear();
        _videoTrack.Clear();
        _songTrack.Bar(0, 1, TrimDark);
        _videoTrack.Bar(0, 1, TrimDark);
        for (var i = 0; i < pieces.Count; i++)
        {
            var piece = pieces[i];
            var songEnd = i + 1 < pieces.Count ? pieces[i + 1].SongStartMs : editor.SongMs;
            var color = i % 2 == 0 ? OwnVideoBlue : TrimViolet;
            // The song track shows where each piece's video plays; before the video starts it stays dark.
            var start = Math.Max(piece.SongStartMs, (video.FirstMs - piece.OffsetMs) / speed);
            var end = Math.Min(songEnd, (video.EndMs - piece.OffsetMs) / speed);
            if (start < end) _songTrack.Bar(start / editor.SongMs, end / editor.SongMs, color);
            if (targets != null)
                _videoTrack.Bar(targets[i].Start / video.EndMs, targets[i].End / video.EndMs, color);
            else
                _videoTrack.Bar((piece.SongStartMs * speed + piece.OffsetMs) / video.EndMs,
                    (songEnd * speed + piece.OffsetMs) / video.EndMs, color);
        }
        for (var i = 1; i < pieces.Count; i++)
            _songTrack.Tick(pieces[i].SongStartMs / editor.SongMs, i == selected ? 0.6f : 0.35f, 3f, Color.white);
        if (selected > 0 && selected < pieces.Count)
        {
            var at = pieces[selected].SongStartMs * speed;
            _videoTrack.Tick((at + pieces[selected - 1].OffsetMs) / video.EndMs, 0.6f, 3f, Color.white);
            _videoTrack.Tick((at + pieces[selected].OffsetMs) / video.EndMs, 0.6f, 3f, Color.white);
        }
        _trimHeadTenths = -1;
    }

    // Moves the knobs, their label and the time text. Called at most 10 times a second (the poll), and on actions.
    private void UpdateTrimHead(Editor editor)
    {
        if (_songTrack == null || _videoTrack == null) return;
        if (!TrimReady(editor))
        {
            _songTrack.HideKnob();
            _videoTrack.HideKnob();
            if (_trimTime != null) _trimTime.text = " ";
            return;
        }
        IReadOnlyList<TrimPiece> pieces = editor.Pieces;
        double head;
        if (editor.TrySession is { } trying && ReferenceEquals(_playbackManager.ActiveTrimPreview, trying))
        {
            // During a Try the knobs follow it through its plan. The playhead stays where it was.
            pieces = trying.Pieces;
            head = _playbackManager.TrimPreviewSongMs ?? trying.StartSongTime * 1000.0;
        }
        else if (_songTrack.Pressed && editor.DragFraction is { } fraction) head = fraction * editor.SongMs;
        else
        {
            if (TrimPlaying(editor) && editor.RestartAt == null && _playbackManager.TrimPreviewSongMs is { } songMs)
                editor.PlayheadMs = Math.Max(0, Math.Min(editor.SongMs, songMs));
            head = editor.PlayheadMs;
        }
        UpdateTrimPlayLabel(TrimPlaying(editor));
        var tenths = (long)Math.Floor(head / 100);
        if (tenths == _trimHeadTenths) return;
        _trimHeadTenths = tenths;
        var clock = TrimClock(head);
        _songTrack.MoveKnob(head / editor.SongMs, clock);
        _trimTime.text = $"{clock} / {TrimTime(editor.SongMs)}";
        var video = editor.Video!;
        var videoMs = head * editor.Ticket.Speed + pieces[PieceAt(pieces, head)].OffsetMs;
        if (videoMs >= video.FirstMs && videoMs < video.EndMs) _videoTrack.MoveKnob(videoMs / video.EndMs, null);
        else _videoTrack.HideKnob();
    }

    private IEnumerator PollTrimHead(Editor editor)
    {
        var wait = new WaitForSecondsRealtime(0.1f);
        while (ReferenceEquals(_trimEditor, editor))
        {
            yield return wait;
            if (!ReferenceEquals(_trimEditor, editor)) yield break;
            LogTrimLayout();
            if (!TrimReady(editor)) continue;
            // A press on the song track holds the restart back: its release seeks.
            if (editor.RestartAt is { } restart && Time.realtimeSinceStartup >= restart && _songTrack?.Pressed != true)
            {
                editor.RestartAt = null;
                if (TrimAtEnd(editor)) EnterTrimStill(editor);
                else if (CanPlayTrim(out _)) PlayTrim(editor);
            }
            if (editor.StillPending && _trimOperation == null)
            {
                editor.StillPending = false;
                RedrawTimeline(editor);
                if (!editor.PreviewFailed && _playbackManager.ActiveTrimPreview == null) EnterTrimStill(editor);
            }
            UpdateTrimHead(editor);
        }
    }

    // Once per game session: the trim view's real sizes, for checking the layout budget in VR.
    private void LogTrimLayout()
    {
        if (_trimLayoutLogged || _trimLayout == null) return;
        _trimLayoutLogged = true;
        var layout = (RectTransform)_trimLayout.transform;
        var view = (RectTransform)_trimView.transform;
        var parent = view.parent as RectTransform;
        var timeline = (RectTransform)_trimTimeline.transform;
        var track = _songTrack != null ? _songTrack.Rect.rect : default;
        var parentSize = parent != null ? parent.rect.size : Vector2.zero;
        _loggingService.Debug(
            FormattableString.Invariant($"Trim view layout: preferred {LayoutUtility.GetPreferredWidth(layout):F1} x {LayoutUtility.GetPreferredHeight(layout):F1}, ") +
            FormattableString.Invariant($"content rect {layout.rect.width:F1} x {layout.rect.height:F1}, view rect {view.rect.width:F1} x {view.rect.height:F1}, ") +
            FormattableString.Invariant($"parent rect {parentSize.x:F1} x {parentSize.y:F1}, ") +
            FormattableString.Invariant($"trim-timeline rect {timeline.rect.width:F1} x {timeline.rect.height:F1}, song track {track.width:F1} x {track.height:F1}"));
    }
}
