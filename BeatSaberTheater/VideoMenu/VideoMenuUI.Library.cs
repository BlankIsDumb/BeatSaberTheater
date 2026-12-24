using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BeatSaberMarkupLanguage.Attributes;
using BeatSaberMarkupLanguage.Components;
using BeatSaberTheater.Library;
using BeatSaberTheater.Settings;
using BeatSaberTheater.Util;
using BeatSaberTheater.Video.Selection;
using HMUI;
using IPA.Utilities.Async;
using JetBrains.Annotations;
using SongCore;
using TMPro;
using UnityEngine;
using UnityEngine.Networking;
using UnityEngine.UI;
using Format = BeatSaberTheater.Settings.VideoFormats.Format;
using Object = UnityEngine.Object;

namespace BeatSaberTheater.VideoMenu;

public partial class VideoMenuUI
{
    [UIComponent("video-library")] private readonly RectTransform _libraryView = null!;
    [UIComponent("library-header")] private readonly TextMeshProUGUI _libraryHeader = null!;
    [UIComponent("library-filter-all")] private readonly Button _libraryAllButton = null!;
    [UIComponent("library-filter-unused")] private readonly Button _libraryUnusedButton = null!;
    [UIComponent("library-filter-unused")] private readonly TextMeshProUGUI _libraryUnusedText = null!;
    [UIComponent("library-list")] private readonly CustomListTableData _libraryList = null!;
    [UIComponent("library-used-by")] private readonly TextMeshProUGUI _libraryUsedBy = null!;
    [UIComponent("library-use-button")] private readonly Button _libraryUseButton = null!;
    [UIComponent("library-delete-button")] private readonly Button _libraryDeleteButton = null!;
    [UIComponent("library-delete-button")] private readonly TextMeshProUGUI _libraryDeleteButtonText = null!;
    [UIComponent("library-footer")] private readonly TextMeshProUGUI _libraryFooter = null!;
    [UIComponent("library-loading")] private readonly TextMeshProUGUI _libraryLoading = null!;
    [UIComponent("library-delete-text")] private readonly TextMeshProUGUI _libraryDeleteText = null!;

    private readonly AssetLibrary _library;
    private readonly LibraryCatalog _catalog;
    private bool _libraryOpen;
    private int _libraryGeneration;
    private int _librarySession;
    private CancellationTokenSource? _libraryCts;
    private LibrarySnapshot? _librarySnapshot;
    private bool _libraryStale;
    private bool _libraryFilterUnused;
    private readonly List<LibraryAsset> _libraryRows = new();
    private int _librarySelected = -1;
    // Unused is the filter the confirmation was opened under; Bulk is "Delete all unused" (Unused with no row selected).
    private (string[] Keys, int Generation, bool Unused, bool Bulk, int UsageRevision)? _libraryDeleteKeys;
    private bool _libraryDeleting;
    private string? _libraryReloadNotice;
    private readonly Dictionary<string, Sprite> _libraryThumbs = new(StringComparer.Ordinal);
    private UnityWebRequest? _libraryThumbRequest;
    private Action<Loader>? _libraryLoadingStarted;
    private Action<Loader, ConcurrentDictionary<string, BeatmapLevel>>? _librarySongsLoaded;

    private static bool SongsReady => Loader.AreSongsLoaded && !Loader.AreSongsLoading;

    [UIAction("on-library-action")]
    [UsedImplicitly]
    private void OnLibraryAction()
    {
        if (!SearchOrLibraryAllowed)
        {
            _loggingService.Info("Refused library open because the map or Theater is unavailable.");
            return;
        }
        if (_libraryOpen) return;

        CancelAutoSync();
        _searchGeneration++;
        _searchService.StopSearch();
        _searchOpen = false;
        _bsmlParserParams.EmitEvent("hide-keyboard");

        _libraryOpen = true;
        _libraryFilterUnused = false;
        var session = ++_librarySession;
        // Capture this open instance. SongCore can deliver events off-thread or after unsubscribing.
        _libraryLoadingStarted = _ => UnityMainThreadTaskScheduler.Factory.StartNew(() =>
        {
            if (!_libraryOpen || _librarySession != session) return;
            _libraryGeneration++;
            CancelLibraryWork();
            InvalidateLibrarySnapshot();
            ShowLibraryLoading("Songs are reloading...");
        });
        _librarySongsLoaded = (_, _) => UnityMainThreadTaskScheduler.Factory.StartNew(() =>
        {
            if (_libraryOpen && _librarySession == session) LoadLibrary();
        });
        Loader.LoadingStartedEvent += _libraryLoadingStarted;
        Loader.SongsLoadedEvent += _librarySongsLoaded;
        _registry.JobEnded += OnLibraryJobEnded;

        _noVideoViewRect.gameObject.SetActive(false);
        _videoDetailsViewRect.gameObject.SetActive(false);
        _videoSearchResultsViewRect.gameObject.SetActive(false);
        _libraryView.gameObject.SetActive(true);
        LoadLibrary();
    }

    private void OnLibraryJobEnded(string key, Format format, JobOutcome outcome)
    {
        if (!_libraryOpen || _libraryDeleting) return;
        // The selection's own job refreshes through Changed(JobEnded). Jobs from other maps affect the catalog too.
        if (_currentVideo?.Source.AssetKey == key && _config.Format == format) return;
        LoadLibrary();
    }

    private void LoadLibrary()
    {
        var generation = ++_libraryGeneration;
        CancelLibraryWork();
        _libraryCts = new CancellationTokenSource();
        InvalidateLibrarySnapshot();
        if (!SongsReady)
        {
            ShowLibraryLoading("Songs are still loading. Open the library again in a moment.");
            return;
        }

        ShowLibraryLoading("Checking maps...");
        LoadLibraryAsync(generation, _libraryCts.Token).LogErrors(_loggingService, "Loading video library");
    }

    private async Task LoadLibraryAsync(int generation, CancellationToken token)
    {
        LibrarySnapshot? snapshot = null;
        Exception? failure = null;
        try
        {
            // SongCore's collections and official repositories are captured before dispatching file work.
            var levels = _catalog.CaptureLevels();
            var protectedKeys = _selectionService.GetLibraryProtectedKeys();
            snapshot = await _catalog.LoadAsync(levels, protectedKeys, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        catch (Exception e) { failure = e; }

        await UnityMainThreadTaskScheduler.Factory.StartNew(() =>
        {
            if (!_libraryOpen || generation != _libraryGeneration) return;
            if (!SongsReady)
            {
                ShowLibraryLoading("Songs are reloading...");
                return;
            }

            if (snapshot == null)
            {
                if (failure != null) _loggingService.Error(failure);
                ShowLibraryLoading("Couldn't read the video library. See the log.");
                return;
            }

            _librarySnapshot = snapshot;
            _libraryStale = false;
            _libraryLoading.gameObject.SetActive(false);
            ApplyLibrarySnapshot(snapshot);
            if (_libraryReloadNotice is { } notice) _libraryUsedBy.text = notice;
            _libraryReloadNotice = null;
            _loggingService.Info($"Library: {snapshot.Assets.Count} videos, {snapshot.MapsChecked} maps checked " +
                $"({snapshot.MapsSkipped} skipped, {snapshot.MapsUnreadable} unreadable), " +
                $"capture {snapshot.CaptureMs} ms, scan {snapshot.WorkerMs} ms");
            _coroutineStarter.StartCoroutine(LoadLibraryThumbnails(snapshot.Assets, generation));
        });
    }

    private void CancelLibraryWork()
    {
        _libraryCts?.Cancel();
        _libraryCts?.Dispose();
        _libraryCts = null;

        // The coroutine owns disposal. Abort now so its successor only has one live thumbnail request.
        _libraryThumbRequest?.Abort();
        _libraryThumbRequest = null;
    }

    private void ShowLibraryLoading(string message)
    {
        _libraryLoading.text = message;
        _libraryLoading.gameObject.SetActive(true);
    }

    private void InvalidateLibrarySnapshot()
    {
        _librarySnapshot = null;
        _libraryStale = true;
        CloseLibraryDeleteModal();
        ClearLibraryRows();
        _libraryList.TableView.ReloadData();
        _libraryHeader.text = "";
        _libraryFooter.text = "";
        _libraryUsedBy.text = "";
        _libraryUnusedText.text = "Unused";
        _libraryAllButton.interactable = _libraryUnusedButton.interactable = false;
        RefreshLibraryActionButtons();
    }

    private void ClearLibraryRows()
    {
        _librarySelected = -1;
        _libraryRows.Clear();
        _libraryList.Data.Clear();
        _libraryList.TableView.ClearSelection();
    }

    private void ApplyLibrarySnapshot(LibrarySnapshot snapshot)
    {
        _libraryHeader.text = snapshot.Assets.Count == 0 ? "No videos in your library yet" :
            $"{snapshot.Assets.Count} {VideoNoun(snapshot.Assets.Count)}, " +
            $"{LibrarySize(snapshot.Assets.Sum(asset => asset.TotalSize))}";
        _libraryUnusedText.text = $"Unused ({snapshot.UnusedKeys.Count})";
        var footer = $"Checked {snapshot.MapsChecked} installed {MapNoun(snapshot.MapsChecked)}. " +
            "Playlists and other game folders aren't counted.";
        var skipped = snapshot.MapsSkipped + snapshot.MapsUnreadable;
        if (skipped > 0) footer += $" {skipped} {MapNoun(skipped)} couldn't be checked.";
        if (snapshot.Unreadable > 0)
            footer += $" {snapshot.Unreadable} library {(snapshot.Unreadable == 1 ? "folder" : "folders")} " +
                "couldn't be read (see log).";
        _libraryFooter.text = footer;
        RebuildLibraryRows(snapshot);
    }

    private void RebuildLibraryRows(LibrarySnapshot snapshot)
    {
        ClearLibraryRows();
        _libraryAllButton.interactable = _libraryFilterUnused;
        _libraryUnusedButton.interactable = !_libraryFilterUnused;
        var year = DateTime.Now.Year;
        foreach (var asset in snapshot.Assets)
        {
            if (_libraryFilterUnused && !snapshot.UnusedKeys.Contains(asset.Key)) continue;
            var title = TheaterFileHelpers.FilterEmoji(asset.Title ?? "Untitled Video");
            // The subtext is rich text (EnsureRichTextRows), so keep the author literal.
            var author = System.Text.RegularExpressions.Regex.Replace(
                TheaterFileHelpers.FilterEmoji(asset.Author ?? "Unknown author"), "</noparse>", "",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
            var formats = string.Join(", ", asset.Media.Select(file =>
                $"{ShortFormatName(file.Format)} {LibrarySize(file.Size)}"));
            var count = LibraryUsers(asset.Key).Count;
            var usage = count == 0 ? "no known maps" : $"used by {count} {MapNoun(count)}";
            var date = asset.NewestUtc.ToLocalTime();
            var dateText = date.ToString(date.Year == year ? "d MMM" : "d MMM yyyy", CultureInfo.InvariantCulture);
            var length = TheaterFileHelpers.SecondsToString(asset.Duration ?? 0);
            var cut = asset.Trim is { } trim ? $"   |   <color=#BE82FF>CUT {length}" +
                (trim.OriginalDurationMs is { } original ? $" of {TrimTime(original)}" : "") + "</color>" : "";
            var cell = new CustomListTableData.CustomCellInfo($"[{length}] {title}",
                $"<noparse>{author}</noparse>   |   {formats}{cut}   |   {usage}   |   {dateText}");
            if (_libraryThumbs.TryGetValue(asset.Key, out var icon)) cell.Icon = icon;
            _libraryRows.Add(asset);
            _libraryList.Data.Add(cell);
        }

        EnsureRichTextRows(_libraryList);
        _libraryList.TableView.ReloadData();
        _libraryUsedBy.text = "";
        RefreshLibraryActionButtons();
    }

    private IEnumerator LoadLibraryThumbnails(IReadOnlyList<LibraryAsset> assets, int generation)
    {
        foreach (var asset in assets)
        {
            if (!_libraryOpen || generation != _libraryGeneration) yield break;
            if (asset.Source.YouTubeId is not { } id || _libraryThumbs.ContainsKey(asset.Key)) continue;

            // Nothing reads the pixels, so the CPU copy can go.
            using var request = UnityWebRequestTexture.GetTexture($"https://i.ytimg.com/vi/{id}/mqdefault.jpg", nonReadable: true);
            _libraryThumbRequest = request;
            yield return request.SendWebRequest();
            if (ReferenceEquals(_libraryThumbRequest, request)) _libraryThumbRequest = null;
            if (!_libraryOpen || generation != _libraryGeneration) yield break;
            if (request.result != UnityWebRequest.Result.Success) continue;

            var tex = ((DownloadHandlerTexture)request.downloadHandler).texture;
            var sprite = Sprite.Create(tex, new Rect(0, 0, tex.width, tex.height), Vector2.one * 0.5f, 100, 1);
            _libraryThumbs[asset.Key] = sprite;
            // Filters may have replaced the list while the request was in flight.
            var index = _libraryRows.FindIndex(row => row.Key == asset.Key);
            if (index < 0) continue;
            _libraryList.Data[index].Icon = sprite;
            _libraryList.TableView.ReloadDataKeepingPosition();
        }
    }

    private static string ShortFormatName(Format format) => format switch
    {
        Format.Mp4 => "MP4",
        Format.Vp9 => "VP9",
        Format.Webm => "WebM",
        _ => VideoFormats.ToName(format)
    };

    private static string LibrarySize(long bytes) => bytes < 1073741824
        ? (bytes / 1048576d).ToString("0", CultureInfo.InvariantCulture) + " MB"
        : (bytes / 1073741824d).ToString("0.0", CultureInfo.InvariantCulture) + " GB";

    private static string MapNoun(int count) => count == 1 ? "map" : "maps";
    private static string VideoNoun(int count) => count == 1 ? "video" : "videos";

    private IReadOnlyList<string> LibraryUsers(string key) =>
        _librarySnapshot?.Users.TryGetValue(key, out var names) == true ? names : Array.Empty<string>();

    private static string LibraryUserNames(IReadOnlyList<string> names) =>
        string.Join(", ", names.Take(3)) + (names.Count > 3 ? $" and {names.Count - 3} more" : "");

    private LibraryAsset? SelectedLibraryAsset => _librarySelected >= 0 && _librarySelected < _libraryRows.Count
        ? _libraryRows[_librarySelected] : null;

    private bool CanActOnLibrary => _libraryOpen && !_libraryStale && !_libraryDeleting && SongsReady;

    private void RefreshLibraryActionButtons()
    {
        var snapshot = _librarySnapshot;
        var hasSelection = SelectedLibraryAsset != null;
        var canAct = CanActOnLibrary && snapshot != null;
        _libraryUseButton.interactable = canAct && hasSelection;
        // In Unused, a selected row deletes just that video; with none selected, the button deletes all unused.
        if (_libraryFilterUnused && snapshot != null && !hasSelection)
        {
            var count = snapshot.UnusedKeys.Count;
            var size = snapshot.Assets.Where(asset => snapshot.UnusedKeys.Contains(asset.Key)).Sum(asset => asset.TotalSize);
            _libraryDeleteButtonText.text = $"Delete all unused ({count} {VideoNoun(count)}, {LibrarySize(size)})";
            _libraryDeleteButton.interactable = canAct && count > 0 && snapshot.Complete;
        }
        else
        {
            _libraryDeleteButtonText.text = "Delete video";
            _libraryDeleteButton.interactable = canAct && hasSelection;
        }
    }

    [UIAction("on-library-select-cell")]
    [UsedImplicitly]
    private void OnLibrarySelectCell(TableView view, int selection)
    {
        _librarySelected = selection;
        _libraryUsedBy.text = "";
        if (SelectedLibraryAsset is { } asset)
        {
            var names = LibraryUsers(asset.Key);
            var text = names.Count == 0 ? "No known installed map uses this video." :
                $"Used by: {LibraryUserNames(names)}";
            if (asset.Trim != null)
            {
                text = "Made from the original video.\r\n" + text;
                if (_config.Format != VideoFormats.Format.Mp4) text += "\r\nTrimmed videos need the MP4 format.";
            }
            else if (!asset.Media.Any(file => file.Format == _config.Format))
                text += $"\r\nNot downloaded as {VideoFormats.ToName(_config.Format)} yet. Using it starts a download.";
            _libraryUsedBy.text = text;
        }

        RefreshLibraryActionButtons();
    }

    [UIAction("on-library-filter-all")]
    [UsedImplicitly]
    private void OnLibraryFilterAll() => SetLibraryFilter(false);

    [UIAction("on-library-filter-unused")]
    [UsedImplicitly]
    private void OnLibraryFilterUnused() => SetLibraryFilter(true);

    private void SetLibraryFilter(bool unused)
    {
        if (_librarySnapshot is not { } snapshot) return;
        CloseLibraryDeleteModal();
        _libraryFilterUnused = unused;
        RebuildLibraryRows(snapshot);
    }

    [UIAction("on-library-use")]
    [UsedImplicitly]
    private void OnLibraryUse()
    {
        if (!CanActOnLibrary || SelectedLibraryAsset is not { } asset || !SearchOrLibraryAllowed)
        {
            _loggingService.Info("Refused library choice because the selection is no longer available.");
            return;
        }

        if (!_selectionService.SaveLibraryChoice(asset, out var error))
        {
            _libraryUsedBy.text = error ?? "Couldn't save your video choice. See the log.";
            return;
        }

        CloseLibrary();
        SetupVideoDetails();
    }

    [UIAction("on-library-delete")]
    [UsedImplicitly]
    private void OnLibraryDelete()
    {
        if (!CanActOnLibrary || _librarySnapshot is not { } snapshot)
        {
            _loggingService.Info("Refused library delete because the library is no longer current.");
            return;
        }

        string[] keys;
        string text;
        var bulk = _libraryFilterUnused && SelectedLibraryAsset == null;
        if (bulk)
        {
            if (!snapshot.Complete || snapshot.UnusedKeys.Count == 0)
            {
                _loggingService.Info("Refused bulk library delete because the scan is incomplete or has no unused videos.");
                return;
            }

            var unusedAssets = snapshot.Assets.Where(asset => snapshot.UnusedKeys.Contains(asset.Key)).ToArray();
            keys = unusedAssets.Select(asset => asset.Key).ToArray();
            var size = LibrarySize(unusedAssets.Sum(asset => asset.TotalSize));
            text = $"Delete {keys.Length} unused {VideoNoun(keys.Length)} ({size})? Checked {snapshot.MapsChecked} " +
                "installed maps. A video used only by a playlist or another game folder would be deleted too.";
        }
        else
        {
            if (SelectedLibraryAsset is not { } asset)
            {
                _loggingService.Info("Refused library delete because no video is selected.");
                return;
            }
            keys = new[] { asset.Key };
            var names = LibraryUsers(asset.Key);
            var usage = names.Count == 0 ? "No known installed map uses it." :
                $"Used by {names.Count} {MapNoun(names.Count)}: {LibraryUserNames(names)}. They'll need to download it again.";
            var title = TheaterFileHelpers.FilterEmoji(asset.Title ?? "Untitled Video");
            text = $"Delete \"{title}\"? {usage} Its files ({LibrarySize(asset.TotalSize)}) are deleted.";
        }

        _libraryDeleteKeys = (keys, _libraryGeneration, _libraryFilterUnused, bulk, snapshot.UsageRevision);
        _libraryDeleteText.text = text;
        _bsmlParserParams.EmitEvent("show-library-delete");
    }

    [UIAction("on-library-delete-confirm")]
    [UsedImplicitly]
    private void OnLibraryDeleteConfirm()
    {
        var ticket = _libraryDeleteKeys;
        CloseLibraryDeleteModal();
        if (!CanActOnLibrary || _librarySnapshot is not { } snapshot || ticket is not { } capture ||
            capture.Generation != _libraryGeneration || capture.Unused != _libraryFilterUnused ||
            (capture.Bulk && !snapshot.Complete))
        {
            _loggingService.Info("Refused library delete because its confirmation is no longer current.");
            return;
        }

        _libraryDeleting = true;
        RefreshLibraryActionButtons();
        if (capture.Bulk)
            RecheckAndDeleteUnused(capture.Keys, capture.UsageRevision).LogErrors(_loggingService, "Deleting unused videos");
        else
            StartLibraryDelete(capture.Keys, false, snapshot.UnusedKeys, capture.UsageRevision);
    }

    private void StartLibraryDelete(string[] keys, bool requireUnused, ISet<string> unusedKeys, int usageRevision)
    {
        var session = _librarySession;
        _selectionService.DeleteLibraryAssets(keys, requireUnused, unusedKeys, usageRevision, (_, failures) =>
        {
            _libraryDeleting = false;
            if (!_libraryOpen) return;
            if (_librarySession == session && failures.Count > 0)
                _libraryReloadNotice = $"Couldn't delete some videos: {failures[0]}";
            LoadLibrary();
        });
    }

    private async Task RecheckAndDeleteUnused(string[] keys, int confirmedUsageRevision)
    {
        var generation = _libraryGeneration;
        LibrarySnapshot? fresh = null;
        try
        {
            _libraryUsedBy.text = "Checking maps...";
            var levels = _catalog.CaptureLevels();
            var protectedKeys = _selectionService.GetLibraryProtectedKeys();
            // The generation check below discards rechecks superseded by a reload or close.
            fresh = await _catalog.LoadAsync(levels, protectedKeys, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            _loggingService.Error(e);
        }

        await UnityMainThreadTaskScheduler.Factory.StartNew(() =>
        {
            if (!_libraryOpen || generation != _libraryGeneration || !SongsReady || fresh == null || !fresh.Complete)
            {
                _libraryDeleting = false;
                _loggingService.Info("Refused bulk library delete because the recheck didn't complete.");
                if (_libraryOpen && generation == _libraryGeneration)
                    LoadLibrary();
                else if (_libraryOpen)
                    RefreshLibraryActionButtons();
                return;
            }

            if (confirmedUsageRevision != fresh.UsageRevision)
            {
                _libraryDeleting = false;
                foreach (var key in keys)
                    _loggingService.Info($"Library delete {key}: refused. {VideoSelectionService.LibraryUsageChangedNote}");
                _libraryReloadNotice = $"Couldn't delete some videos: {VideoSelectionService.LibraryUsageChangedNote}";
                LoadLibrary();
                return;
            }

            StartLibraryDelete(keys, true, fresh.UnusedKeys, fresh.UsageRevision);
        });
    }

    [UIAction("on-library-delete-cancel")]
    [UsedImplicitly]
    private void CloseLibraryDeleteModal()
    {
        if (_libraryDeleteKeys == null) return;
        _libraryDeleteKeys = null;
        _bsmlParserParams?.EmitEvent("hide-library-delete");
    }

    [UIAction("on-library-search")]
    [UsedImplicitly]
    private void OnLibrarySearch()
    {
        CloseLibrary();
        if (SearchOrLibraryAllowed) SearchAction();
        else SetupVideoDetails();
    }

    [UIAction("on-library-back")]
    [UsedImplicitly]
    private void OnLibraryBack()
    {
        CloseLibrary();
        SetupVideoDetails();
    }

    private void CloseLibrary()
    {
        _libraryOpen = false;
        _libraryGeneration++;
        CancelLibraryWork();
        if (_libraryLoadingStarted != null) Loader.LoadingStartedEvent -= _libraryLoadingStarted;
        if (_librarySongsLoaded != null) Loader.SongsLoadedEvent -= _librarySongsLoaded;
        _libraryLoadingStarted = null;
        _librarySongsLoaded = null;
        _registry.JobEnded -= OnLibraryJobEnded;
        CloseLibraryDeleteModal();

        _librarySnapshot = null;
        _libraryReloadNotice = null;
        if (_libraryView != null) _libraryView.gameObject.SetActive(false);
        if (_libraryList != null) ClearLibraryRows();
        foreach (var sprite in _libraryThumbs.Values)
        {
            Object.Destroy(sprite.texture);
            Object.Destroy(sprite);
        }
        _libraryThumbs.Clear();
    }
}
