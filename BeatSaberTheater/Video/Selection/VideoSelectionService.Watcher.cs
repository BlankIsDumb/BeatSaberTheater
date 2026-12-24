using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
using BeatSaberTheater.Library;
using BeatSaberTheater.Video.Config;
using BS_Utils.Utilities;
using UnityEngine;

namespace BeatSaberTheater.Video.Selection;

// Outside config edits are found by comparing file stamps at a few moments (after a song, when the Theater tab opens,
// when the game regains focus, before guarded buttons). No folder watchers: Unity's Mono implements them by polling.
internal sealed partial class VideoSelectionService
{
    private readonly struct FileStamp : IEquatable<FileStamp>
    {
        private static readonly FileStamp UnreadableStamp = new(false, -1, default);

        private readonly bool _exists;
        private readonly long _length;
        private readonly DateTime _lastWriteUtc;

        private FileStamp(bool exists, long length, DateTime lastWriteUtc)
        {
            _exists = exists;
            _length = length;
            _lastWriteUtc = lastWriteUtc;
        }

        public bool Readable => _length >= 0;

        public static FileStamp Read(string path)
        {
            try
            {
                var info = new FileInfo(path);
                // Length throws for a missing file.
                return info.Exists ? new FileStamp(true, info.Length, info.LastWriteTimeUtc) : new FileStamp(false, 0, default);
            }
            catch (Exception e) when (e is PathTooLongException or IOException or UnauthorizedAccessException)
            {
                return UnreadableStamp;
            }
        }

        public bool Equals(FileStamp other) =>
            _exists == other._exists && _length == other._length && _lastWriteUtc == other._lastWriteUtc;

        public override bool Equals(object? obj) => obj is FileStamp other && Equals(other);

        public override int GetHashCode() => _length.GetHashCode() ^ _lastWriteUtc.GetHashCode();
    }

    // The configs this selection reads, stamped at the start of each Rebuild.
    private readonly Dictionary<string, FileStamp> _watchedStamps = new(StringComparer.OrdinalIgnoreCase);

    // Theater's own last write per path: the text's hash and the stamp right after the write.
    private readonly Dictionary<string, (string Hash, FileStamp Stamp)> _writeRecords = new(StringComparer.OrdinalIgnoreCase);

    private bool _inSong;
    private bool _pendingSave;
    private bool _pendingSpeedChanged;
    private int _pendingGeneration;
    private Coroutine? _pendingSaveCoroutine;

    // Raised with the selection generation when a deferred sync save fails.
    public event Action<int>? DeferredSaveFailed;

    private void SubscribeChangeChecks()
    {
        BSEvents.gameSceneLoaded += OnGameSceneLoaded;
        BSEvents.menuSceneLoaded += OnMenuSceneLoaded;
        Application.focusChanged += OnFocusChanged;
        Application.quitting += FlushPendingSave;
    }

    private void UnsubscribeChangeChecks()
    {
        BSEvents.gameSceneLoaded -= OnGameSceneLoaded;
        BSEvents.menuSceneLoaded -= OnMenuSceneLoaded;
        Application.focusChanged -= OnFocusChanged;
        Application.quitting -= FlushPendingSave;
    }

    private void OnGameSceneLoaded() => _inSong = true;

    private void OnMenuSceneLoaded()
    {
        _inSong = false;
        CheckForExternalChanges();
    }

    private void OnFocusChanged(bool focused)
    {
        if (focused) CheckForExternalChanges();
        else FlushPendingSave();
    }

    private void TakeWatchedStamps()
    {
        _watchedStamps.Clear();
        if (_mapDir != null)
        {
            Stamp(_mapDir, VideoLoader.LEGACY_CONFIG_FILENAME);
            Stamp(_mapDir, VideoLoader.CONFIG_FILENAME);
        }

        foreach (var dir in new[] { _primaryDir, _fallbackDir })
        {
            if (dir == null) continue;
            Stamp(dir, VideoLoader.LEGACY_CONFIG_FILENAME);
            Stamp(dir, VideoLoader.CONFIG_FILENAME);
            Stamp(dir, VideoOverlay.FileName);
        }

        void Stamp(string dir, string name)
        {
            string path;
            try { path = Path.GetFullPath(Path.Combine(dir, name)); }
            catch (Exception e) when (e is PathTooLongException or IOException or ArgumentException or NotSupportedException)
            {
                _log.Debug($"Couldn't watch {name} in {dir}: {e.Message}");
                return;
            }

            _watchedStamps[path] = FileStamp.Read(path);
        }
    }

    private bool StampsChanged()
    {
        foreach (var watched in _watchedStamps)
            if (!FileStamp.Read(watched.Key).Equals(watched.Value)) return true;
        return false;
    }

    private void RefreshWatchedStamp(string fullPath, FileStamp stamp)
    {
        if (_watchedStamps.ContainsKey(fullPath)) _watchedStamps[fullPath] = stamp;
    }

    // Main thread. After a song, when the Theater tab opens and when the game regains focus.
    internal void CheckForExternalChanges()
    {
        if (_disposed || (CurrentLevel == null && _editorDir == null) || !_config.TheaterActive || _inSong) return;
        // Check first: flushing first would overwrite the outside edit.
        if (StampsChanged())
        {
            HandleExternalChange(CancelPendingSave());
            return;
        }

        FlushPendingSave();
    }

    // The outside edit wins over a pending sync save.
    private void HandleExternalChange(bool droppedPendingSave)
    {
        if (droppedPendingSave)
            _log.Info("Dropped a pending sync change because this map's video config changed outside the game.");
        if (_disposed) return;
        if (!_authoring && _primaryDir != null && _fallbackDir != null)
            _bindingDir = LibraryPaths.ChooseBindingDir(_primaryDir, _fallbackDir);
        Rebuild(SelectionChangeReason.Rebuilt);
    }

    // Replaces the old watcher debounce guard: refuse a button press made against a config that changed outside.
    private bool ChangedOutside(string action, out string? error)
    {
        if (!StampsChanged())
        {
            error = null;
            return false;
        }

        HandleExternalChange(CancelPendingSave());
        Refuse(action, SelectionChangedNote, out error);
        return true;
    }

    // The speed slider and offset buttons: save once the changes stop for 0.5 s.
    public void RequestSaveSync(bool speedChanged)
    {
        _pendingSpeedChanged = (_pendingSave && _pendingSpeedChanged) || speedChanged;
        _pendingSave = true;
        _pendingGeneration = Generation;
        StopPendingSaveCoroutine();
        _pendingSaveCoroutine = _coroutines.StartCoroutine(PendingSaveDelay());
    }

    private IEnumerator PendingSaveDelay()
    {
        yield return new WaitForSecondsRealtime(0.5f);
        _pendingSaveCoroutine = null;
        RunPendingSave();
    }

    public void FlushPendingSave()
    {
        if (!_pendingSave) return;
        StopPendingSaveCoroutine();
        RunPendingSave();
    }

    private void RunPendingSave()
    {
        if (!_pendingSave) return;
        var generation = _pendingGeneration;
        var speedChanged = _pendingSpeedChanged;
        _pendingSave = _pendingSpeedChanged = false;
        if (generation != Generation) return;
        if (StampsChanged())
        {
            HandleExternalChange(true);
            return;
        }

        if (!SaveSyncNow(out _))
        {
            DeferredSaveFailed?.Invoke(generation);
            return;
        }

        if (speedChanged && Current != null) _log.Info($"Playback speed set to {Current.PlaybackSpeed:0.00}x");
    }

    // Returns whether a save was pending.
    private bool CancelPendingSave()
    {
        var pending = _pendingSave;
        _pendingSave = _pendingSpeedChanged = false;
        StopPendingSaveCoroutine();
        return pending;
    }

    private void StopPendingSaveCoroutine()
    {
        // On a settings restart the starter's GameObject can be destroyed first.
        if (_pendingSaveCoroutine != null && _coroutines != null) _coroutines.StopCoroutine(_pendingSaveCoroutine);
        _pendingSaveCoroutine = null;
    }

    private void WriteTracked(string path, string text)
    {
        var fullPath = Path.GetFullPath(path);
        var hash = AtomicFile.Sha256Hex(Encoding.UTF8.GetBytes(text));
        if (_writeRecords.TryGetValue(fullPath, out var record) && record.Hash == hash && record.Stamp.Readable)
        {
            var current = FileStamp.Read(fullPath);
            if (current.Equals(record.Stamp))
            {
                RefreshWatchedStamp(fullPath, current);
                return;
            }
        }

        AtomicFile.WriteAllText(fullPath, text);
        var stamp = FileStamp.Read(fullPath);
        _writeRecords[fullPath] = (hash, stamp);
        RefreshWatchedStamp(fullPath, stamp);
    }

    // After Theater deletes a config.
    private void ForgetWrite(string path)
    {
        var fullPath = Path.GetFullPath(path);
        _writeRecords.Remove(fullPath);
        RefreshWatchedStamp(fullPath, FileStamp.Read(fullPath));
    }
}
