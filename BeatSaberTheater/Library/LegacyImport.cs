using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using BeatSaberTheater.Settings;
using BeatSaberTheater.Util;
using BeatSaberTheater.Video;
using BeatSaberTheater.Video.Config;
using BeatSaberTheater.Video.Selection;
using BS_Utils.Utilities;
using IPA.Utilities.Async;
using Newtonsoft.Json;
using SongCore;
using Zenject;
using Format = BeatSaberTheater.Settings.VideoFormats.Format;

namespace BeatSaberTheater.Library;

internal static class LibraryMutationGate
{
    internal enum Kind { Import, LibraryDelete, Trim }

    private static readonly object Sync = new();
    private static bool _importing;
    private static int _deleting;
    private static bool _trimming;
    internal const string TrimmingNote = "A video is being trimmed.";
    internal static bool Trimming { get { lock (Sync) return _trimming; } }

    internal static bool Busy { get { lock (Sync) return _importing || _trimming || _deleting != 0; } }
    internal static bool Importing { get { lock (Sync) return _importing; } }

    internal static bool TryEnter(Kind kind)
    {
        lock (Sync)
        {
            if (_importing || _trimming || (kind != Kind.LibraryDelete && _deleting != 0)) return false;
            if (kind == Kind.Import) _importing = true;
            else if (kind == Kind.Trim) _trimming = true;
            else _deleting++;
            return true;
        }
    }

    internal static void Exit(Kind kind)
    {
        lock (Sync)
        {
            if (kind == Kind.Import) _importing = false;
            else if (kind == Kind.Trim) _trimming = false;
            else _deleting--;
        }
    }
}

internal sealed class LegacyImport : IInitializable, IDisposable
{
    internal enum ImportState { Idle, Scanning, Importing, Paused }
    internal enum ScanOutcome { Import, Merge, Keep, Skip, Unused, Done }
    internal enum StopReason { None, Stopped, Reloaded, OutOfSpace }

    internal sealed record Folder(string Path, string? DisplayName = null, string? RelativeName = null)
    {
        internal bool Binding => DisplayName == null;
    }

    internal sealed record Group(string Path, Folder Folder, FileStamp Stamp, VideoSource Source, Format Format,
        AssetMetadata Metadata, IReadOnlyList<Reference> References, string? Veto)
    {
        internal string Key => Source.AssetKey!;
    }

    internal sealed record Row(string Path, ScanOutcome Outcome, string? Key, Format? Format, long Bytes,
        string? Reason = null, Group? Group = null, bool Projected = false)
    {
        internal bool Vetoed => Group?.Veto != null && Outcome is ScanOutcome.Import or ScanOutcome.Merge;
        internal bool Actionable => Outcome == ScanOutcome.Import || (Outcome == ScanOutcome.Merge && !Vetoed);
        internal bool CanDelete => Actionable && !Vetoed;
    }

    internal sealed record LegacyScan(int Generation, bool Current, int SongEpoch, DateTime ScanTime,
        IReadOnlyList<Row> Rows, IReadOnlyList<FolderConfigs> Folders, string? DeleteVeto, bool StagingLinked)
    {
        internal int Count(ScanOutcome outcome) => Rows.Count(row => row.Outcome == outcome);
        internal long Bytes(ScanOutcome outcome) => Rows.Where(row => row.Outcome == outcome).Sum(row => row.Bytes);
        internal int Actionable => Rows.Count(row => row.Actionable);
        internal int Merges => Rows.Count(row => row.Outcome == ScanOutcome.Merge && !row.Vetoed);
        internal int Vetoed => Rows.Count(row => row.Vetoed);
        internal long BytesToCopy => Bytes(ScanOutcome.Import);
        internal long BytesToDelete => Rows.Where(row => row.CanDelete).Sum(row => row.Bytes);
        internal IEnumerable<string> DeletionSet => Rows.Where(row => row.CanDelete).Select(row => row.Path);
        internal IEnumerable<Group> MapDeletes => Rows.Where(row => row.CanDelete && !row.Group!.Folder.Binding)
            .Select(row => row.Group!);
    }

    internal sealed record RunResult(int Moved, int Merged, int Kept, int Failed, int Completed, int Total,
        StopReason Stop);

    internal readonly record struct FileStamp(long Length, DateTime LastWriteUtc);
    internal enum ConfigState { Absent, Valid, Invalid, Inaccessible }

    internal sealed record MediaReference(string Path, string Property, Format Format, bool Absolute);
    internal sealed record ConfigRead(string Path, FileStamp? Stamp, ConfigState State, VideoSource? Source = null,
        AssetMetadata? Metadata = null, IReadOnlyList<MediaReference>? Media = null);
    internal sealed record FolderConfigs(Folder Folder, string Winner, ConfigRead Cinema, ConfigRead Theater)
    {
        internal ConfigRead WinningConfig => Paths.Equals(Winner, Cinema.Path) ? Cinema : Theater;
        internal bool Inaccessible => Cinema.State == ConfigState.Inaccessible || Theater.State == ConfigState.Inaccessible;
    }

    internal sealed record Reference(Folder Folder, ConfigRead Config, MediaReference Media, bool Winner)
    {
        internal VideoSource Source => Config.Source!;
    }

    private enum ItemOutcome { Moved, Merged, ImportedKept, MergedKept, Kept, Failed, Stopped }
    private readonly record struct ItemResult(ItemOutcome Outcome, string? Reason = null);
    private readonly record struct Original(FileStamp Stamp, byte[] Hash);
    private sealed class ItemWork
    {
        internal bool KeyReserved;
        internal bool PathReserved;
        internal bool Published;
        internal bool Deleted;
        internal bool UnselectedHandoff;
    }

    internal const string SongsLoading = "Songs are still loading. Try again in a moment.";
    internal const string ResultsChanged = "The results changed. Find old videos again.";
    private const string Finishing = "Finishing a previous delete or import. Try again in a moment.";
    private const string Reloaded = "songs reloaded; find old videos again";
    private const string Changed = "changed since the scan; find old videos again";
    private const string LinkedFolder = "a Theater folder is a link";
    private const string UnreadableConfig = "a config couldn't be read";
    private const string OutsideFolders = "outside Theater's folders, left alone";
    private const string DifferentCopy = "differs from the library copy";
    private const string UnverifiedLibrary = "library folder can't be verified";
    private const string CannotVerifyCopy = "the library copy couldn't be verified";
    private const int MiB = 1024 * 1024;
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;

    private readonly LibraryCatalog _catalog;
    private readonly VideoLoader _loader;
    private readonly AssetLibrary _library;
    private readonly DownloadRegistry _registry;
    private readonly VideoSelectionService _selection;
    private readonly LoggingService _log;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly CancellationToken _lifetimeToken;
    private CancellationTokenSource? _work;
    private int _workSongEpoch;
    private int _songEpoch;
    private int _generation;
    private volatile bool _disposed;
    // Scene events and the posted admission/handoff run on Unity's thread. Waiters only hold the signal's Task.
    private bool _inGame;
    private TaskCompletionSource<bool>? _menuSignal;
    private TaskCompletionSource<bool>? _songsReadySignal;

    public LegacyImport(LibraryCatalog catalog, VideoLoader loader, AssetLibrary library, DownloadRegistry registry,
        VideoSelectionService selection, LoggingService log)
    {
        _catalog = catalog;
        _loader = loader;
        _library = library;
        _registry = registry;
        _selection = selection;
        _log = log;
        _lifetimeToken = _lifetime.Token;
    }

    internal ImportState State { get; private set; }
    internal LegacyScan? LatestScan { get; private set; }
    internal RunResult? LatestRun { get; private set; }
    internal (int Completed, int Total) Progress { get; private set; }
    internal string? Notice { get; private set; }
    internal event Action? StateChanged;

    private static bool SongsReady => Loader.AreSongsLoaded && !Loader.AreSongsLoading;
    private int SongEpoch => Volatile.Read(ref _songEpoch);

    public void Initialize()
    {
        Loader.LoadingStartedEvent += OnLoadingStarted;
        Loader.SongsLoadedEvent += OnSongsLoaded;
        Events.TheaterActivated += OnTheaterActivated;
        BSEvents.gameSceneLoaded += OnGameSceneLoaded;
        BSEvents.menuSceneLoaded += OnMenuSceneLoaded;
    }

    public void Dispose()
    {
        _disposed = true;
        _lifetime.Cancel();
        Loader.LoadingStartedEvent -= OnLoadingStarted;
        Loader.SongsLoadedEvent -= OnSongsLoaded;
        Events.TheaterActivated -= OnTheaterActivated;
        BSEvents.gameSceneLoaded -= OnGameSceneLoaded;
        BSEvents.menuSceneLoaded -= OnMenuSceneLoaded;
        _lifetime.Dispose();
    }

    private void OnLoadingStarted(Loader _)
    {
        if (_disposed) return;
        // SongCore can raise this off-thread. Checks before delete see the new epoch before this post runs.
        Interlocked.Increment(ref _songEpoch);
        OnLoadingStartedAsync().LogErrors(_log, "Invalidating the old video scan");
    }

    private async Task OnLoadingStartedAsync()
    {
        try
        {
            await Post(() =>
            {
                if (LatestScan is { Current: true } scan && scan.SongEpoch != SongEpoch)
                {
                    InvalidateScan();
                    if (State == ImportState.Idle) Notice = ResultsChanged;
                }
                if (_workSongEpoch != SongEpoch) _work?.Cancel();
                Notify();
                return true;
            }, _lifetimeToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
    }

    private void OnSongsLoaded(Loader loader, ConcurrentDictionary<string, BeatmapLevel> levels) =>
        SignalSongsReady().LogErrors(_log, "Resuming the old video rescan");

    private async Task SignalSongsReady()
    {
        try
        {
            await Post(() =>
            {
                _songsReadySignal?.TrySetResult(true);
                _songsReadySignal = null;
                return true;
            }, _lifetimeToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_disposed) { }
    }

    private void OnTheaterActivated(bool _) => OnGameSceneLoaded();
    private void OnGameSceneLoaded()
    {
        if (!_disposed) _inGame = true;
    }

    private void OnMenuSceneLoaded()
    {
        if (_disposed) return;
        _inGame = false;
        _menuSignal?.TrySetResult(true);
        _menuSignal = null;
    }

    internal void Scan() => StartScan(afterImport: false);

    private void StartScan(bool afterImport)
    {
        if (_disposed) return;
        if (State != ImportState.Idle)
        {
            _log.Info("Refused old video scan. An old video scan or import is already running.");
            return;
        }

        if (!afterImport) LatestRun = null;
        InvalidateScan();
        var songEpoch = SongEpoch;
        if (!SongsReady) { Refuse("scan", SongsLoading); return; }
        if (LibraryMutationGate.Busy) { Refuse("scan", LibraryMutationGate.Trimming ? LibraryMutationGate.TrimmingNote : Finishing); return; }

        var generation = ++_generation;
        var stopwatch = Stopwatch.StartNew();
        Folder[] maps;
        try
        {
            maps = CaptureMaps();
        }
        catch (Exception e)
        {
            _log.Error(e);
            Refuse("scan", "Couldn't check old videos. See the log.");
            return;
        }

        var work = StartWork(songEpoch, ImportState.Scanning);
        Task.Run(() => ScanAsync(generation, songEpoch, maps, stopwatch, work))
            .LogErrors(_log, "Checking old videos");
    }

    private Folder[] CaptureMaps()
    {
        var maps = new Dictionary<string, Folder>(Paths);
        foreach (var level in _catalog.CaptureLevels())
        {
            if (!level.IsCustom || level.Authoring || level.MapDir == null) continue;
            var dir = CanonicalDirectory(level.MapDir);
            if (LibraryPaths.IsUnderOrEqual(LibraryPaths.TheaterOstRoot, dir) ||
                LibraryPaths.IsUnderOrEqual(LibraryPaths.LibraryRoot, dir) || maps.ContainsKey(dir)) continue;

            var display = level.Level.songName;
            if (level.Level.allMappers is { Length: > 0 } mappers)
                display += $" ({string.Join(", ", mappers)})";
            maps.Add(dir, new Folder(dir, TheaterFileHelpers.FilterEmoji(display), Path.GetFileName(dir)));
        }

        return maps.Values.ToArray();
    }

    internal bool Import(int scanGeneration)
    {
        if (_disposed) return false;
        var songEpoch = SongEpoch;
        if (State != ImportState.Idle || !SongsReady ||
            LatestScan is not { Current: true, Actionable: > 0 } scan ||
            scan.Generation != scanGeneration || scan.SongEpoch != songEpoch)
            return Refuse("import", ResultsChanged);

        if (!LibraryMutationGate.TryEnter(LibraryMutationGate.Kind.Import)) return Refuse("import", LibraryMutationGate.Trimming ? LibraryMutationGate.TrimmingNote : Finishing);

        if (scan.StagingLinked)
        {
            LibraryMutationGate.Exit(LibraryMutationGate.Kind.Import);
            return Refuse("import", "Couldn't import old videos because the staging folder is a link.");
        }

        try
        {
            LatestRun = null;
            Progress = (0, scan.Actionable);
            _selection.RetirePlaybackForImport();
            var work = StartWork(songEpoch, ImportState.Importing);
            Task.Run(() => RunAsync(scan, work)).LogErrors(_log, "Importing old videos");
            return true;
        }
        catch
        {
            LibraryMutationGate.Exit(LibraryMutationGate.Kind.Import);
            throw;
        }
    }

    internal void Stop() => _work?.Cancel();

    private CancellationTokenSource StartWork(int songEpoch, ImportState state)
    {
        var work = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeToken);
        _work = work;
        _workSongEpoch = songEpoch;
        State = state;
        Notice = null;
        Notify();
        return work;
    }

    private bool Refuse(string action, string reason)
    {
        _log.Info($"Refused old video {action}. {reason}");
        Notice = reason;
        Notify();
        return false;
    }

    private void InvalidateScan()
    {
        if (LatestScan is { Current: true } current) LatestScan = current with { Current = false };
    }

    private void Notify()
    {
        try { StateChanged?.Invoke(); }
        catch (Exception e) { _log.Error(e); }
    }

    private Task<T> Post<T>(Func<T> action, CancellationToken token) =>
        UnityMainThreadTaskScheduler.Factory.StartNew(() =>
        {
            if (_disposed) throw new OperationCanceledException(_lifetimeToken);
            token.ThrowIfCancellationRequested();
            return action();
        }, token);

    private async Task<T> InMenu<T>(Func<T> action, bool pause, CancellationToken token)
    {
        while (true)
        {
            var (signal, result) = await Post<(Task? Signal, T Result)>(() =>
            {
                if (!_inGame) return (null, action());
                _menuSignal ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                if (pause && State != ImportState.Paused)
                {
                    State = ImportState.Paused;
                    Notify();
                }
                return (_menuSignal.Task, default(T)!);
            }, token).ConfigureAwait(false);

            if (signal == null) return result;
            await WaitCancellable(signal, token).ConfigureAwait(false);
        }
    }

    private static async Task WaitCancellable(Task task, CancellationToken token)
    {
        var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (token.Register(() => cancelled.TrySetResult(true)))
        {
            await Task.WhenAny(task, cancelled.Task).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
        }
        await task.ConfigureAwait(false);
    }

    internal static string Size(long bytes) => bytes < 1024L * MiB ? Megabytes(bytes) :
        (bytes / (1024.0 * MiB)).ToString("0.0", CultureInfo.InvariantCulture) + " GB";

    private static string Megabytes(long bytes) =>
        (bytes / (double)MiB).ToString("0.0", CultureInfo.InvariantCulture) + " MB";


    private async Task ScanAsync(int generation, int songEpoch, Folder[] maps, Stopwatch stopwatch,
        CancellationTokenSource work)
    {
        var token = work.Token;
        LegacyScan? result = null;
        string? notice = null;
        try
        {
            result = ScanFiles(generation, songEpoch, maps, stopwatch, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            notice = songEpoch == SongEpoch ? "Stopped checking old videos." : ResultsChanged;
        }
        catch (Exception e)
        {
            _log.Error(e);
            notice = "Couldn't check old videos. See the log.";
        }
        finally
        {
            try
            {
                await Post(() =>
                {
                    if (songEpoch != SongEpoch) Notice = ResultsChanged;
                    else if (result != null && !token.IsCancellationRequested) LatestScan = result;
                    else Notice = notice ?? "Stopped checking old videos.";
                    _work = null;
                    State = ImportState.Idle;
                    Notify();
                    return true;
                }, _lifetimeToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_disposed) { }
            finally { work.Dispose(); }
        }
    }

    private LegacyScan ScanFiles(int generation, int songEpoch, Folder[] maps, Stopwatch stopwatch,
        CancellationToken token)
    {
        var deleteVeto = CheckManagedFolders(out var stagingLinked);
        var bindings = new List<Folder>();
        ReadBindingFolders(bindings, ref deleteVeto, token);
        var index = new ReferenceIndex();
        foreach (var folder in bindings.Concat(maps))
        {
            token.ThrowIfCancellationRequested();
            var configs = ReadFolder(folder, null);
            index.Update(configs);
            if (configs.Inaccessible) deleteVeto ??= UnreadableConfig;
        }

        var rows = new Dictionary<string, Row>(Paths);
        foreach (var configs in index.Folders)
        {
            token.ThrowIfCancellationRequested();
            var unreadable = configs.WinningConfig.State is ConfigState.Invalid or ConfigState.Inaccessible;
            if (!unreadable && !configs.Folder.Binding) continue;

            try
            {
                foreach (var file in Directory.EnumerateFiles(configs.Folder.Path))
                {
                    token.ThrowIfCancellationRequested();
                    var path = Path.GetFullPath(file);
                    if (LibraryPaths.FormatOfPath(path) is not { } format) continue;
                    if (unreadable || index.ForPath(path).Count == 0)
                    {
                        try
                        {
                            if (ReadStamp(path) is { } stamp)
                                rows[path] = unreadable
                                    ? new Row(path, ScanOutcome.Skip, null, format, stamp.Length, "config unreadable")
                                    : new Row(path, ScanOutcome.Unused, null, format, stamp.Length);
                        }
                        catch (Exception e) when (IsFileError(e))
                        {
                            rows[path] = new Row(path, ScanOutcome.Skip, null, format, 0, e.Message);
                        }
                    }
                }
            }
            catch (Exception e) when (IsFileError(e))
            {
                if (e is not (FileNotFoundException or DirectoryNotFoundException))
                    _log.Info($"Refused to list old videos in {configs.Folder.Path}. {e.Message}");
            }
        }

        var groups = new List<Group>();
        foreach (var path in index.PathsWithReferences)
        {
            token.ThrowIfCancellationRequested();
            if (rows.ContainsKey(path)) continue;
            var references = index.ForPath(path);
            var nominees = references.Where(Nominates).ToArray();
            if (nominees.Length == 0) continue;

            var first = nominees[0];
            var source = first.Source;
            var format = first.Media.Format;
            var folder = BindingLocation(path) is { } binding ? new Folder(binding) : first.Folder;
            long length = 0;
            try
            {
                var stamp = ReadStamp(path);
                length = stamp?.Length ?? 0;
                if (nominees.Any(reference => reference.Source.AssetKey != source.AssetKey ||
                        reference.Media.Format != format))
                    rows[path] = Skip("configs disagree about this file");
                else if (LibraryPaths.FormatOfPath(path) != format)
                    rows[path] = Skip("extension doesn't match the format");
                else if (stamp == null)
                    rows[path] = _library.TryGetPresent(source, format, out _)
                        ? new Row(path, ScanOutcome.Done, source.AssetKey, format, 0,
                            "explicit file absent, library copy available")
                        : Skip("file missing");
                else if (!SafeLocation(folder, path))
                    rows[path] = Skip(OutsideFolders);
                else
                    groups.Add(new Group(path, folder, stamp.Value, source, format, first.Config.Metadata!,
                        Array.AsReadOnly(references.ToArray()), deleteVeto ?? DeleteVeto(path, source, format, references)));
            }
            catch (Exception e) when (IsFileError(e))
            {
                rows[path] = Skip(e.Message);
            }

            Row Skip(string reason) => new(path, ScanOutcome.Skip, source.AssetKey, format, length, reason);
        }

        var slots = new Dictionary<(string, Format), (VideoSource Source, Lazy<byte[]> Hash)>();
        var buffer = new byte[MiB];
        var ordered = new List<Row>();
        foreach (var group in groups.OrderBy(group => !group.Folder.Binding).ThenBy(group => group.Path, Paths))
        {
            token.ThrowIfCancellationRequested();
            ordered.Add(Project(group, slots, buffer, token));
        }

        ordered.AddRange(rows.Values.OrderBy(row => row.Path, Paths));
        var scan = new LegacyScan(generation, true, songEpoch, DateTime.UtcNow,
            Array.AsReadOnly(ordered.Where(row => row.Outcome != ScanOutcome.Done).ToArray()),
            Array.AsReadOnly(index.Folders.ToArray()), deleteVeto, stagingLinked);
        foreach (var row in ordered)
        {
            var detail = row.Reason;
            if (row.Group?.Veto is { } veto)
                detail = detail == null ? veto : $"{detail}; {veto}";
            var outcome = row.Projected ? $"{row.Outcome} (projected)" : row.Outcome.ToString();
            _log.Info($"Old video scan: {outcome} {row.Key ?? "-"} ({row.Format?.ToString() ?? "-"}) " +
                      $"{row.Bytes} {row.Path}{Detail(detail)}");
        }

        _log.Info($"Old videos scan: {scan.Count(ScanOutcome.Import)} to import, {scan.Merges} already in the library, " +
                  $"{scan.Count(ScanOutcome.Keep) + scan.Vetoed} kept, {scan.Count(ScanOutcome.Skip)} skipped, " +
                  $"{scan.Count(ScanOutcome.Unused)} unused, {Megabytes(scan.BytesToCopy)} to copy, " +
                  $"{Megabytes(scan.BytesToDelete)} to delete, {stopwatch.ElapsedMilliseconds} ms");
        return scan;
    }

    private Row Project(Group group, Dictionary<(string, Format), (VideoSource Source, Lazy<byte[]> Hash)> slots,
        byte[] buffer, CancellationToken token)
    {
        try
        {
            if (_registry.IsKeyBusy(group.Key)) return Result(ScanOutcome.Skip, "a download for this video is running");

            if (_library.TryGetPresent(group.Source, group.Format, out var path))
            {
                var same = HashFile(group.Path, buffer, token).SequenceEqual(HashFile(path, buffer, token));
                return same ? Result(ScanOutcome.Merge) : Result(ScanOutcome.Keep, DifferentCopy + ", left alone");
            }

            var slot = (group.Key, group.Format);
            if (slots.TryGetValue(slot, out var first))
            {
                if (!SameSource(first.Source, group.Source)) return Result(ScanOutcome.Skip, UnverifiedLibrary);
                var same = HashFile(group.Path, buffer, token).SequenceEqual(first.Hash.Value);
                return same ? Result(ScanOutcome.Merge, projected: true)
                    : Result(ScanOutcome.Keep, DifferentCopy + ", left alone", projected: true);
            }

            if (_library.GetState(group.Source) == AssetFolderState.Unverifiable)
                return Result(ScanOutcome.Skip, UnverifiedLibrary);

            // Keep the first path for a slot. Its hash is computed only if a second original needs to compare.
            slots.Add(slot, (group.Source, new Lazy<byte[]>(() => HashFile(group.Path, buffer, token))));
            return Result(ScanOutcome.Import);
        }
        catch (Exception e) when (IsFileError(e) || e is CryptographicException)
        {
            return Result(ScanOutcome.Skip, e.Message);
        }

        Row Result(ScanOutcome outcome, string? reason = null, bool projected = false) =>
            new(group.Path, outcome, group.Key, group.Format, group.Stamp.Length, reason, group, projected);
    }

    private sealed class ReferenceIndex
    {
        private readonly Dictionary<string, FolderConfigs> _folders = new(Paths);
        private readonly Dictionary<string, List<Reference>> _references = new(Paths);

        internal IEnumerable<FolderConfigs> Folders => _folders.Values;
        internal IEnumerable<string> PathsWithReferences => _references.Keys;
        internal bool HasFolder(string dir) => _folders.ContainsKey(dir);
        internal IReadOnlyList<Reference> ForPath(string path) =>
            _references.TryGetValue(path, out var references) ? references : Array.Empty<Reference>();

        internal void Update(FolderConfigs folder)
        {
            if (_folders.TryGetValue(folder.Folder.Path, out var old))
            {
                foreach (var reference in References(old))
                {
                    var list = _references[reference.Media.Path];
                    list.Remove(reference);
                    if (list.Count == 0) _references.Remove(reference.Media.Path);
                }
            }

            _folders[folder.Folder.Path] = folder;
            foreach (var reference in References(folder))
            {
                if (!_references.TryGetValue(reference.Media.Path, out var list))
                    _references.Add(reference.Media.Path, list = new List<Reference>());
                list.Add(reference);
            }
        }

        private static IEnumerable<Reference> References(FolderConfigs folder)
        {
            foreach (var config in new[] { folder.Cinema, folder.Theater })
            {
                if (config.Media == null) continue;
                foreach (var media in config.Media)
                    yield return new Reference(folder.Folder, config, media, Paths.Equals(config.Path, folder.Winner));
            }
        }
    }

    private void ReadBindingFolders(List<Folder> folders, ref string? veto, CancellationToken token)
    {
        var ost = LibraryPaths.TheaterOstRoot;
        var byId = Path.Combine(ost, "_byid");
        var primaryRead = Read(ost, byId);
        var fallbackRead = Read(byId, null);
        if (!primaryRead || !fallbackRead) veto ??= UnreadableConfig;

        bool Read(string root, string? excluded)
        {
            var ok = true;
            try
            {
                if (excluded == null && IsLinked(root)) return true;
                foreach (var entry in Directory.EnumerateDirectories(root))
                {
                    token.ThrowIfCancellationRequested();
                    var dir = CanonicalDirectory(entry);
                    if (Paths.Equals(dir, excluded)) continue;
                    try
                    {
                        if (IsLinked(dir)) _log.Debug($"Ignoring linked legacy video folder: {dir}");
                        else folders.Add(new Folder(dir));
                    }
                    catch (Exception e) when (IsFileError(e))
                    {
                        _log.Debug($"Could not check legacy video folder {dir}: {e}");
                        ok = false;
                    }
                }
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            catch (Exception e) when (IsFileError(e))
            {
                _log.Debug($"Could not list legacy video folders in {root}: {e}");
                ok = false;
            }
            return ok;
        }
    }

    private FolderConfigs ReadFolder(Folder folder, FolderConfigs? previous)
    {
        var cinema = ReadConfig(folder, VideoLoader.LEGACY_CONFIG_FILENAME, previous?.Cinema);
        var theater = ReadConfig(folder, VideoLoader.CONFIG_FILENAME, previous?.Theater);
        if (previous != null && ReferenceEquals(cinema, previous.Cinema) && ReferenceEquals(theater, previous.Theater))
            return previous;

        string winner;
        try { winner = VideoLoader.GetConfigPath(folder.Path, strict: true); }
        catch (Exception e) when (IsFileError(e))
        {
            // The strict lookup probes cinema first and does not fall back on an access error.
            winner = cinema.Path;
            cinema = Inaccessible(cinema.Path, cinema.Stamp, e);
        }
        return new FolderConfigs(folder, winner, cinema, theater);
    }

    private ConfigRead ReadConfig(Folder folder, string name, ConfigRead? previous)
    {
        var path = Path.Combine(folder.Path, name);
        FileStamp? stamp = null;
        string text;
        try
        {
            stamp = ReadStamp(path);
            if (previous != null && previous.State != ConfigState.Inaccessible && previous.Stamp == stamp)
                return previous;
            if (stamp == null) return new ConfigRead(path, null, ConfigState.Absent);
            text = File.ReadAllText(path);
        }
        catch (FileNotFoundException) { return new ConfigRead(path, null, ConfigState.Absent); }
        catch (DirectoryNotFoundException) { return new ConfigRead(path, null, ConfigState.Absent); }
        catch (Exception e) when (IsFileError(e)) { return Inaccessible(path, stamp, e); }

        try
        {
            // This is the same deserializer as VideoLoader.LoadConfig; reading separately preserves access errors.
            var config = JsonConvert.DeserializeObject<VideoConfig>(text);
            if (config != null)
            {
                config.DownloadedFormats ??= new Dictionary<Format, string>();
                var source = VideoSource.Parse(config, folder.Path, folder.Binding ? LocalBase.Binding : LocalBase.Map);
                var media = new List<MediaReference>();
                foreach (var pair in config.DownloadedFormats)
                {
                    if (pair.Value == null) continue;
                    try
                    {
                        var canonical = Path.GetFullPath(pair.Value);
                        media.Add(new MediaReference(canonical, $"downloadedFormats:{pair.Key}", pair.Key,
                            IsAbsolute(pair.Value)));
                    }
                    catch (Exception e) when (IsInvalidPath(e))
                    {
                        _log.Debug($"Ignoring unresolvable explicit video path in {path}: {e.Message}");
                    }
                }

                if (source.ExplicitPath is { } explicitPath && LibraryPaths.FormatOfPath(explicitPath) is { } format)
                    media.Add(new MediaReference(explicitPath, "videoFile", format, true));

                return new ConfigRead(path, stamp, ConfigState.Valid, source,
                    new AssetMetadata(config.title, config.author, config.duration),
                    Array.AsReadOnly(media.Distinct().ToArray()));
            }
        }
        catch (JsonException e)
        {
            _log.Debug($"Ignoring invalid old video config {path}: {e.Message}");
            return new ConfigRead(path, stamp, ConfigState.Invalid);
        }

        _log.Debug($"Ignoring invalid old video config {path}: the file holds no config.");
        return new ConfigRead(path, stamp, ConfigState.Invalid);
    }

    private ConfigRead Inaccessible(string path, FileStamp? stamp, Exception error)
    {
        _log.Debug($"Couldn't read old video config {path}: {error.Message}");
        return new ConfigRead(path, stamp, ConfigState.Inaccessible);
    }

    private static bool Nominates(Reference reference)
    {
        if (!reference.Winner || reference.Source.AssetKey == null || !reference.Media.Absolute) return false;
        var path = reference.Media.Path;
        if (reference.Folder.Binding) return BindingLocation(path) != null;
        return reference.Media.Property != "videoFile" &&
            Paths.Equals(Path.GetDirectoryName(path), reference.Folder.Path);
    }

    private static string? BindingLocation(string path)
    {
        var root = LibraryPaths.DirectoryPrefix(LibraryPaths.TheaterOstRoot);
        if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return null;
        var parts = path.Substring(root.Length).Split(Path.DirectorySeparatorChar);
        return parts.Length == (Paths.Equals(parts[0], "_byid") ? 3 : 2) ? Path.GetDirectoryName(path) : null;
    }

    private static string? DeleteVeto(string path, VideoSource source, Format format, IReadOnlyList<Reference> references)
    {
        foreach (var reference in references)
        {
            if (!SameSource(reference.Source, source) || reference.Media.Format != format)
                return "another config still needs this file";

            foreach (var other in reference.Config.Media!)
            {
                if (other.Format != format || Paths.Equals(other.Path, path)) continue;
                try
                {
                    if (GetAttributes(other.Path) != null)
                        return "another config has a different explicit file";
                }
                catch (Exception e) when (IsFileError(e))
                {
                    return $"another explicit file couldn't be checked: {e.Message}";
                }
            }
        }

        return null;
    }

    private static bool SameSource(VideoSource first, VideoSource second) =>
        first.AssetKey == second.AssetKey && first.Kind == second.Kind &&
        first.YouTubeId == second.YouTubeId && first.DownloadUrl == second.DownloadUrl;

    private static bool SameReferences(IReadOnlyList<Reference> scanned, IReadOnlyList<Reference> current) =>
        scanned.Count == current.Count && scanned.All(old => current.Any(now =>
            Paths.Equals(old.Config.Path, now.Config.Path) && old.Winner == now.Winner &&
            old.Folder.Binding == now.Folder.Binding && old.Media.Property == now.Media.Property &&
            old.Media.Format == now.Media.Format && old.Media.Absolute == now.Media.Absolute &&
            SameSource(old.Source, now.Source) && old.Source.Identity == now.Source.Identity &&
            Paths.Equals(old.Source.ExplicitPath, now.Source.ExplicitPath)));

    private string? CheckManagedFolders(out bool stagingLinked)
    {
        stagingLinked = false;
        try
        {
            stagingLinked = IsLinked(LibraryPaths.StagingRoot);
            if (stagingLinked || IsLinked(LibraryPaths.LibraryRoot) ||
                IsLinked(Path.Combine(LibraryPaths.TheaterOstRoot, "_byid"))) return LinkedFolder;
            return null;
        }
        catch (Exception e) when (IsFileError(e))
        {
            _log.Debug($"Couldn't check managed old video folders: {e}");
            return "a Theater folder couldn't be checked";
        }
    }

    private static bool IsLinked(string path) =>
        GetAttributes(path) is { } attributes && (attributes & FileAttributes.ReparsePoint) != 0;

    private static bool SafeLocation(Folder folder, string file) => folder.Binding
        ? LibraryPaths.IsTheaterLegacyMedia(file)
        : LibraryPaths.IsTheaterDownloadInMapFolder(folder.Path, file);

    private static FileAttributes? GetAttributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static FileStamp? ReadStamp(string path)
    {
        if (GetAttributes(path) is not { } attributes) return null;
        if ((attributes & FileAttributes.Directory) != 0) throw new IOException($"Expected a file: {path}");
        var file = new FileInfo(path);
        return new FileStamp(file.Length, file.LastWriteTimeUtc);
    }

    private static string CanonicalDirectory(string path)
    {
        var full = Path.GetFullPath(path);
        var trimmed = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var root = Path.GetPathRoot(full);
        return trimmed.Length < root.Length ? root : trimmed;
    }

    // Path.IsPathRooted also accepts drive-relative and current-drive-root-relative paths on Windows.
    private static bool IsAbsolute(string path)
    {
        bool Separator(char value) => value == Path.DirectorySeparatorChar || value == Path.AltDirectorySeparatorChar;
        return (path.Length >= 3 && path[1] == Path.VolumeSeparatorChar && Separator(path[2])) ||
               (path.Length >= 2 && Separator(path[0]) && Separator(path[1]));
    }

    private static bool IsFileError(Exception error) =>
        error is IOException or UnauthorizedAccessException or System.Security.SecurityException;

    private static bool IsInvalidPath(Exception error) =>
        error is ArgumentException or NotSupportedException || IsFileError(error);

    private static string Detail(string? reason) => reason == null ? "" : $". {reason}";


    private async Task RunAsync(LegacyScan scan, CancellationTokenSource work)
    {
        var token = work.Token;
        var stopwatch = Stopwatch.StartNew();
        var rows = scan.Rows.Where(row => row.Actionable).ToArray();
        var confirmed = new HashSet<string>(scan.DeletionSet, Paths);
        var index = new ReferenceIndex();
        foreach (var folder in scan.Folders) index.Update(folder);
        var runtime = new RunFiles(scan, confirmed, index);
        var gateHeld = true;
        var completed = 0;
        var moved = 0;
        var merged = 0;
        var kept = 0;
        var failed = 0;
        var stop = StopReason.None;

        try
        {
            await WaitCancellable(_registry.StartupCleanup, token).ConfigureAwait(false);
            if (IsLinked(LibraryPaths.StagingRoot))
                throw new IOException("the staging folder is a link");

            foreach (var row in rows)
            {
                EnsureCurrent(runtime, token);
                var result = await ImportItem(runtime, row, token).ConfigureAwait(false);
                Record(row, result);
                await Post(() =>
                {
                    Progress = (completed, rows.Length);
                    Notify();
                    return true;
                }, _lifetimeToken).ConfigureAwait(false);
            }

            if (scan.SongEpoch != SongEpoch) stop = StopReason.Reloaded;
            else if (token.IsCancellationRequested) stop = StopReason.Stopped;
        }
        catch (OutOfSpaceException)
        {
            stop = StopReason.OutOfSpace;
            if (completed < rows.Length) Record(rows[completed], new ItemResult(ItemOutcome.Failed, "not enough free space"));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested || scan.SongEpoch != SongEpoch || _disposed)
        {
            stop = scan.SongEpoch != SongEpoch ? StopReason.Reloaded : StopReason.Stopped;
            if (stop == StopReason.Reloaded)
            {
                while (completed < rows.Length) Record(rows[completed], new ItemResult(ItemOutcome.Failed, Reloaded));
            }
        }
        catch (Exception e)
        {
            _log.Info($"Refused old video import. {e.Message}");
            while (completed < rows.Length) Record(rows[completed], new ItemResult(ItemOutcome.Failed, e.Message));
        }
        finally
        {
            try
            {
                var suffix = stop switch
                {
                    StopReason.Stopped => ", stopped",
                    StopReason.Reloaded => ", songs reloaded",
                    StopReason.OutOfSpace => ", out of space",
                    _ => ""
                };
                _log.Info($"Old videos import: {moved} moved, {merged} merged, {kept} old copies kept, " +
                          $"{failed} failed, {stopwatch.ElapsedMilliseconds} ms{suffix}");
                await Post(() =>
                {
                    LatestRun = new RunResult(moved, merged, kept, failed, completed, rows.Length, stop);
                    State = ImportState.Idle;
                    Progress = (completed, rows.Length);
                    InvalidateScan();
                    _work = null;
                    LibraryMutationGate.Exit(LibraryMutationGate.Kind.Import);
                    gateHeld = false;
                    Notify();
                    return true;
                }, _lifetimeToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_disposed) { }
            finally
            {
                work.Dispose();
                if (gateHeld) LibraryMutationGate.Exit(LibraryMutationGate.Kind.Import);
            }
        }

        await RefreshAndRescan(scan.Generation).ConfigureAwait(false);

        void Record(Row row, ItemResult result)
        {
            var outcome = result.Outcome switch
            {
                ItemOutcome.Moved => "moved",
                ItemOutcome.Merged => "merged",
                ItemOutcome.ImportedKept => "imported, old copy kept",
                ItemOutcome.MergedKept => "merged, old copy kept",
                ItemOutcome.Kept => "kept",
                ItemOutcome.Stopped => "stopped",
                _ => "failed"
            };
            _log.Info($"Old video {row.Key} ({row.Format}) {row.Path}: {outcome}{Detail(result.Reason)}");

            if (result.Outcome == ItemOutcome.Stopped) return;
            completed++;
            switch (result.Outcome)
            {
                case ItemOutcome.Moved: moved++; break;
                case ItemOutcome.Merged: merged++; break;
                case ItemOutcome.Failed: failed++; break;
                default: kept++; break;
            }
        }
    }

    private async Task RefreshAndRescan(int completedGeneration)
    {
        try
        {
            var refreshed = false;
            while (true)
            {
                var songs = await InMenu<Task?>(() =>
                {
                    if (!refreshed)
                    {
                        _selection.RefreshAfterImport();
                        refreshed = true;
                    }
                    // A manual scan may already have superseded the automatic one while we waited for the menu.
                    if (State != ImportState.Idle || _generation != completedGeneration) return null;
                    if (!SongsReady)
                    {
                        // Reloads also stop imports. Rescan when SongCore actually has a new level list.
                        _songsReadySignal ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                        return _songsReadySignal.Task;
                    }
                    StartScan(afterImport: true);
                    return null;
                }, pause: false, _lifetimeToken).ConfigureAwait(false);

                if (songs == null) return;
                await WaitCancellable(songs, _lifetimeToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_disposed) { }
    }

    private sealed class RunFiles(LegacyScan scan, HashSet<string> confirmed, ReferenceIndex index)
    {
        internal readonly LegacyScan Scan = scan;
        internal readonly HashSet<string> Confirmed = confirmed;
        internal readonly ReferenceIndex Index = index;
        internal readonly byte[] Buffer = new byte[MiB];
        // A new failure vetoes deletion for the rest of this run, even if the file later becomes readable.
        internal string? DeleteVeto = scan.DeleteVeto;
    }

    private sealed class OutOfSpaceException : IOException { }

    private async Task<ItemResult> ImportItem(RunFiles run, Row row, CancellationToken token)
    {
        var group = row.Group!;
        var work = new ItemWork();
        var merged = false;
        try
        {
            var admitted = await InMenu(() =>
            {
                EnsureCurrent(run, token);
                work.KeyReserved = _registry.TryReserveDelete(group.Key);
                if (work.KeyReserved) work.PathReserved = _registry.TryReserveImportPath(group.Path);
                if (State != ImportState.Importing)
                {
                    State = ImportState.Importing;
                    Notify();
                }
                return work.PathReserved;
            }, pause: true, token).ConfigureAwait(false);

            if (!admitted) return new ItemResult(ItemOutcome.Failed, "a download or delete for this video is running");

            EnsureCurrent(run, token);
            if (ReadStamp(group.Path)?.Length != group.Stamp.Length)
                return new ItemResult(ItemOutcome.Failed, Changed);
            if (!SameReferences(group.References, RecheckReferences(run, group.Path, token)))
                return new ItemResult(ItemOutcome.Failed, Changed);

            Original original;
            while (true)
            {
                EnsureCurrent(run, token);
                if (_library.TryGetPresent(group.Source, group.Format, out var libraryPath))
                {
                    original = ReadOriginal(group, run.Buffer, token);
                    if (!original.Hash.SequenceEqual(HashFile(libraryPath, run.Buffer, token)))
                        return new ItemResult(ItemOutcome.Kept, DifferentCopy);
                    merged = true;
                    break;
                }

                if (_library.GetState(group.Source) == AssetFolderState.Unverifiable)
                    return new ItemResult(ItemOutcome.Failed, UnverifiedLibrary);
                if (row.Outcome == ScanOutcome.Merge)
                    return new ItemResult(ItemOutcome.Failed, "the library copy isn't there; find old videos again");

                var (published, copied) = PublishCopy(run, group, work, token);
                if (published == PublishResult.AlreadyPresent) continue;
                if (published != PublishResult.Published)
                    return new ItemResult(ItemOutcome.Failed, $"library publish {published.ToString().ToLowerInvariant()}");
                original = copied;
                break;
            }

            var reason = await DeleteOriginal(run, group, original, work, token).ConfigureAwait(false);
            return reason == null ? new ItemResult(merged ? ItemOutcome.Merged : ItemOutcome.Moved)
                : new ItemResult(merged ? ItemOutcome.MergedKept : ItemOutcome.ImportedKept, reason);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested || run.Scan.SongEpoch != SongEpoch || _disposed)
        {
            var reloaded = run.Scan.SongEpoch != SongEpoch;
            if (work.Published || merged)
                return new ItemResult(merged ? ItemOutcome.MergedKept : ItemOutcome.ImportedKept,
                    reloaded ? Reloaded : "import stopped");
            if (reloaded) throw;
            return new ItemResult(ItemOutcome.Stopped);
        }
        catch (OutOfSpaceException) { throw; }
        catch (Exception e)
        {
            return new ItemResult(ItemOutcome.Failed, e.Message);
        }
        finally
        {
            if (work.KeyReserved || work.PathReserved)
            {
                try
                {
                    await Post(() =>
                    {
                        if (work.UnselectedHandoff) _selection.EndUnselectedImportDelete();
                        if (work.Published || work.Deleted) _library.BumpUsageRevision();
                        if (work.PathReserved) _registry.ReleaseImportPath(group.Path);
                        if (work.KeyReserved) _registry.ReleaseDelete(group.Key);
                        return true;
                    }, _lifetimeToken).ConfigureAwait(false);
                }
                catch (Exception e) when (_disposed)
                {
                    _log.Debug($"Old video import couldn't release reservations in the disposed registry: {e}");
                }
            }
        }
    }

    private IReadOnlyList<Reference> RecheckReferences(RunFiles run, string path, CancellationToken token)
    {
        foreach (var old in run.Index.Folders.ToArray())
        {
            token.ThrowIfCancellationRequested();
            var current = ReadFolder(old.Folder, old);
            if (current.Inaccessible) run.DeleteVeto ??= UnreadableConfig;
            if (!ReferenceEquals(old, current)) run.Index.Update(current);
        }

        var bindingFolders = new List<Folder>();
        ReadBindingFolders(bindingFolders, ref run.DeleteVeto, token);
        foreach (var folder in bindingFolders)
        {
            token.ThrowIfCancellationRequested();
            if (run.Index.HasFolder(folder.Path)) continue;
            var current = ReadFolder(folder, null);
            if (current.Inaccessible) run.DeleteVeto ??= UnreadableConfig;
            run.Index.Update(current);
        }

        return run.Index.ForPath(path);
    }

    private (PublishResult Result, Original Original) PublishCopy(RunFiles run, Group group, ItemWork work,
        CancellationToken token)
    {
        if (IsLinked(LibraryPaths.StagingRoot)) throw new IOException("the staging folder is a link");
        CheckFreeSpace(group.Stamp.Length);
        var directory = Path.Combine(LibraryPaths.StagingRoot, Guid.NewGuid().ToString("N"));
        if (GetAttributes(directory) != null) throw new IOException("the import staging directory already exists");
        Directory.CreateDirectory(directory);
        try
        {
            var staged = Path.Combine(directory, "import" + VideoFormats.GetFileExtension(group.Format));
            Original original;
            using (var destination = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                original = ReadOriginal(group, run.Buffer, token, destination);

            if (!original.Hash.SequenceEqual(HashFile(staged, run.Buffer, token)))
                throw new IOException("the staged copy failed verification");

            EnsureCurrent(run, token);
            var result = _library.Publish(group.Source, group.Format, staged, group.Metadata);
            work.Published = result == PublishResult.Published;
            // Bump at once, not only in the release post, which a menu restart can drop.
            if (work.Published) _library.BumpUsageRevision();
            return (result, original);
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); }
            catch (DirectoryNotFoundException) { }
            catch (Exception e) { _log.Warn($"Couldn't clean old video import staging {directory}: {e}"); }
        }
    }

    private static void CheckFreeSpace(long size)
    {
        long available;
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(LibraryPaths.LibraryRoot));
            available = new DriveInfo(root).AvailableFreeSpace;
        }
        catch (Exception) { return; }

        if (available < 64L * MiB || available - 64L * MiB < size) throw new OutOfSpaceException();
    }

    private async Task<string?> DeleteOriginal(RunFiles run, Group group, Original original, ItemWork work,
        CancellationToken token)
    {
        if (!run.Confirmed.Contains(group.Path)) return group.Veto ?? "the old copy wasn't confirmed for deletion";
        try
        {
            EnsureCurrent(run, token);
            var veto = run.DeleteVeto ?? CheckManagedFolders(out _) ??
                DeleteVeto(group.Path, group.Source, group.Format, run.Index.ForPath(group.Path));
            if (veto != null) return veto;
            if (!_library.TryInspectImportDeleteCopy(group.Source, group.Format, out var libraryPath) ||
                !original.Hash.SequenceEqual(HashFile(libraryPath, run.Buffer, token)))
                return CannotVerifyCopy;

            // Hashing a large library copy can take time. Check again for changed/new references before deleting.
            var references = RecheckReferences(run, group.Path, token);
            if (!SameReferences(group.References, references)) return Changed;
            veto = run.DeleteVeto ?? CheckManagedFolders(out _) ?? DeleteVeto(group.Path, group.Source, group.Format, references);
            if (veto != null) return veto;
            if (ReadStamp(group.Path) != original.Stamp) return Changed;
            if (!SafeLocation(group.Folder, group.Path)) return OutsideFolders;

            var selection = await Post(() =>
            {
                EnsureCurrent(run, token);
                var selectedPath = _selection.Current?.ResolvedPath;
                if (!VideoSelectionService.IsSameImportPath(selectedPath, group.Path))
                {
                    _selection.BeginUnselectedImportDelete(group.Path, libraryPath, group.Source, group.Format);
                    work.UnselectedHandoff = true;
                    return (Selected: false, Kept: (string?)null);
                }
                if (_inGame) return (Selected: true, Kept: "the selected map is starting a song");

                _selection.RetirePlaybackForImport();
                Delete(libraryPath);
                try { _selection.RefreshAfterImport(); }
                catch (Exception e) { _log.Error(e); }
                return (Selected: true, Kept: (string?)null);
            }, token).ConfigureAwait(false);

            if (selection.Kept != null) return selection.Kept;
            if (!selection.Selected) Delete(libraryPath);

            if (group.Folder.Binding) RemoveEmptyBindingFolder(group.Folder.Path);
            return null;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e)
        {
            return e.Message;
        }

        void Delete(string copy)
        {
            EnsureCurrent(run, token);
            // The hash and reference checks take time. Never delete the original unless the copy is still there.
            if (ReadStamp(copy)?.Length != original.Stamp.Length) throw new IOException(CannotVerifyCopy);
            File.Delete(group.Path);
            work.Deleted = true;
            _library.BumpUsageRevision();
        }
    }

    private void RemoveEmptyBindingFolder(string dir)
    {
        try
        {
            if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir, recursive: false);
        }
        catch (Exception e) { _log.Warn($"Couldn't remove empty legacy video folder {dir}: {e}"); }
    }

    private void EnsureCurrent(RunFiles run, CancellationToken token)
    {
        if (run.Scan.SongEpoch != SongEpoch) throw new OperationCanceledException(Reloaded, token);
        token.ThrowIfCancellationRequested();
    }

    private static Original ReadOriginal(Group group, byte[] buffer, CancellationToken token, Stream? copy = null)
    {
        var before = ReadStamp(group.Path);
        if (before is not { } stamp || stamp.Length != group.Stamp.Length) throw new IOException(Changed);
        var hash = HashFile(group.Path, buffer, token, copy);
        if (ReadStamp(group.Path) != before) throw new IOException(Changed);
        return new Original(stamp, hash);
    }

    private static byte[] HashFile(string file, byte[] buffer, CancellationToken token, Stream? copy = null)
    {
        token.ThrowIfCancellationRequested();
        using var source = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, buffer.Length,
            FileOptions.SequentialScan);
        using var sha = SHA256.Create();
        var count = source.Read(buffer, 0, buffer.Length);
        while (count != 0)
        {
            token.ThrowIfCancellationRequested();
            sha.TransformBlock(buffer, 0, count, buffer, 0);
            copy?.Write(buffer, 0, count);
            token.ThrowIfCancellationRequested();
            count = source.Read(buffer, 0, buffer.Length);
        }
        token.ThrowIfCancellationRequested();
        sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return sha.Hash!;
    }
}

