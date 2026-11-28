using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
using BeatSaberTheater.Library;
using BeatSaberTheater.Video.Config;
using IPA.Utilities.Async;
using UnityEngine;

namespace BeatSaberTheater.Video.Selection;

internal sealed partial class VideoSelectionService
{
    private readonly Dictionary<string, string?> _writtenHashes = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _changedPaths = new(StringComparer.OrdinalIgnoreCase);
    private FileSystemWatcher? _mapWatcher;
    private FileSystemWatcher? _bindingWatcher;
    private Coroutine? _debounce;
    private int _debounceGeneration;
    private float _lastWatchEvent;

    private void ArmWatchers()
    {
        if (!_config.TheaterActive) return;
        if (_mapWatcher == null && _mapDir is { } map && Directory.Exists(map))
            _mapWatcher = Watch(map, false);
        if (_bindingWatcher == null && _bindingDir != null && Directory.Exists(LibraryPaths.TheaterOstRoot))
            _bindingWatcher = Watch(LibraryPaths.TheaterOstRoot, true);
    }

    private FileSystemWatcher? Watch(string folder, bool binding)
    {
        FileSystemWatcher? watcher = null;
        try
        {
            watcher = new FileSystemWatcher(folder, "*.json")
            {
                IncludeSubdirectories = binding,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size
            };

            void Queue(object sender, FileSystemEventArgs args)
            {
                var filename = Path.GetFileName(args.FullPath);
                if (!SamePath(filename, VideoLoader.LEGACY_CONFIG_FILENAME) &&
                    !SamePath(filename, VideoLoader.CONFIG_FILENAME) && !SamePath(filename, VideoOverlay.FileName)) return;
                UnityMainThreadTaskScheduler.Factory.StartNew(() =>
                {
                    if (!ReferenceEquals(sender, binding ? _bindingWatcher : _mapWatcher)) return;
                    var dir = Path.GetDirectoryName(args.FullPath);
                    if (binding && !SamePath(dir, _primaryDir) && !SamePath(dir, _fallbackDir)) return;
                    QueueRebuild(args.FullPath);
                });
            }

            watcher.Changed += Queue;
            watcher.Created += Queue;
            watcher.Deleted += Queue;
            watcher.Renamed += Queue;
            watcher.EnableRaisingEvents = true;
            return watcher;
        }
        catch (Exception e)
        {
            watcher?.Dispose();
            _log.Warn($"Could not watch video configs at {folder}: {e}");
            return null;
        }
    }

    private void QueueRebuild(string path)
    {
        if (_debounce != null && _debounceGeneration != Generation)
        {
            _coroutines.StopCoroutine(_debounce);
            _debounce = null;
            _changedPaths.Clear();
        }

        _changedPaths.Add(path);
        _lastWatchEvent = Time.realtimeSinceStartup;
        if (_debounce == null)
        {
            _debounceGeneration = Generation;
            _debounce = _coroutines.StartCoroutine(Debounce(Generation));
        }
    }

    private IEnumerator Debounce(int generation)
    {
        while (Time.realtimeSinceStartup - _lastWatchEvent < 0.5f) yield return null;
        _debounce = null;
        if (Generation != generation)
        {
            _changedPaths.Clear();
            yield break;
        }

        var rebuild = false;
        foreach (var path in _changedPaths)
        {
            if (_writtenHashes.TryGetValue(path, out var ownHash))
            {
                try
                {
                    if (ownHash == null ? !File.Exists(path) : AtomicFile.Sha256Hex(File.ReadAllBytes(path)) == ownHash)
                        continue;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    _log.Debug(e.ToString());
                }

                _writtenHashes.Remove(path);
            }

            rebuild = true;
        }

        _changedPaths.Clear();
        if (rebuild) Rebuild(SelectionChangeReason.Rebuilt);
    }

    private void WriteTracked(string path, string text)
    {
        var fullPath = Path.GetFullPath(path);
        AtomicFile.WriteAllText(fullPath, text);
        _writtenHashes[fullPath] = AtomicFile.Sha256Hex(Encoding.UTF8.GetBytes(text));
    }

    private void DisposeWatchers()
    {
        _mapWatcher?.Dispose();
        _bindingWatcher?.Dispose();
        _mapWatcher = _bindingWatcher = null;
        if (_debounce != null) _coroutines.StopCoroutine(_debounce);
        _debounce = null;
        _writtenHashes.Clear();
        _changedPaths.Clear();
    }
}
