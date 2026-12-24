using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using BeatSaberTheater.Services;
using BeatSaberTheater.Settings;
using BeatSaberTheater.Util;
using IPA.Utilities.Async;
using Format = BeatSaberTheater.Settings.VideoFormats.Format;

namespace BeatSaberTheater.Library;

internal enum JobOutcome { Published, AlreadyPresent, Failed, TimedOut, Cancelled, Refused }
internal enum JobPhase { Preparing, Downloading, DownloadingVideo, DownloadingAudio, Converting, Cancelling }

internal sealed class JobSnapshot
{
    public JobSnapshot(JobPhase phase, float progress = 0f, float? convertingPercent = null)
    {
        Phase = phase;
        Progress = progress;
        ConvertingPercent = convertingPercent;
    }

    public JobPhase Phase { get; }
    public float Progress { get; }
    public float? ConvertingPercent { get; }
}

internal sealed class DownloadRegistry : YoutubeDLServiceBase, IDisposable
{
    private readonly AssetLibrary _library;
    private readonly ConcurrentDictionary<(string, Format), DownloadJob> _jobs = new();
    private readonly ConcurrentDictionary<(string, Format), string> _errors = new();
    private readonly ConcurrentDictionary<string, byte> _deleting = new(StringComparer.Ordinal);
    // Reservations survive an App container replacement while a render drains its worker.
    private static readonly ConcurrentDictionary<string, byte> RenderKeys = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _importPaths = new(StringComparer.OrdinalIgnoreCase);
    private Task _startupCleanup = Task.CompletedTask;
    internal Task StartupCleanup => _startupCleanup;
    private volatile bool _disposed;

    public DownloadRegistry(PluginConfig config, LoggingService log, YtDlpUpdateService updateService, AssetLibrary library)
        : base(log, updateService, config)
    {
        _library = library;
    }

    public event Action<string, Format>? JobUpdated;
    public event Action<string, Format, JobOutcome>? JobEnded;

    public override void Initialize()
    {
        base.Initialize();
        _startupCleanup = Task.Run(() =>
        {
            try
            {
                if (!Directory.Exists(LibraryPaths.StagingRoot)) return;
                if ((File.GetAttributes(LibraryPaths.StagingRoot) & FileAttributes.ReparsePoint) != 0)
                {
                    _loggingService.Warn("Skipped startup cleanup of a linked download staging directory.");
                    return;
                }
                foreach (var dir in Directory.EnumerateDirectories(LibraryPaths.StagingRoot))
                {
                    try { Directory.Delete(dir, true); }
                    catch (Exception e) { _loggingService.Warn($"Could not clear download staging {dir}: {e}"); }
                }
            }
            catch (Exception e) { _loggingService.Warn(e); }
        });
    }

    public void Dispose()
    {
        _disposed = true;
        foreach (var job in _jobs.Values) job.Cancel();
    }

    public bool TryGetJob(string key, Format format, out JobSnapshot snapshot)
    {
        if (_jobs.TryGetValue((key, format), out var job))
        {
            snapshot = job.Snapshot;
            return true;
        }

        snapshot = null!;
        return false;
    }

    public string? GetLastError(string key, Format format) =>
        _errors.TryGetValue((key, format), out var error) ? error : null;

    // Start and delete admission both run on the main thread. The worker can only remove completed jobs.
    internal bool IsKeyBusy(string key) =>
        IsRenderReserved(key) || IsDeleteReserved(key) || _jobs.Any(entry => entry.Key.Item1 == key);

    internal static bool IsRenderReserved(string key) => RenderKeys.ContainsKey(key);
    internal bool TryReserveRender(string parentKey) => !IsKeyBusy(parentKey) && RenderKeys.TryAdd(parentKey, 0);
    internal bool AttachRenderTarget(string key) => !IsKeyBusy(key) && RenderKeys.TryAdd(key, 0);
    internal static void ReleaseRender(string parentKey, string? target)
    {
        if (target != null) RenderKeys.TryRemove(target, out _);
        RenderKeys.TryRemove(parentKey, out _);
    }

    internal bool TryReserveDelete(string key) => !IsKeyBusy(key) && _deleting.TryAdd(key, 0);
    internal void ReleaseDelete(string key) => _deleting.TryRemove(key, out _);
    internal bool IsDeleteReserved(string key) => _deleting.ContainsKey(key);

    // Import callers pass the canonical path. Delete Video can hold the path as originally configured.
    internal bool TryReserveImportPath(string path) => _importPaths.TryAdd(path, 0);
    internal void ReleaseImportPath(string path) => _importPaths.TryRemove(path, out _);
    internal bool IsImportPath(string path) => _importPaths.ContainsKey(Path.GetFullPath(path));

    public void Start(VideoSource source, Format format, VideoQuality.Mode quality, AssetMetadata meta)
    {
        if (_disposed || !source.IsDownloadable || source.AssetKey is not { } key)
        {
            _loggingService.Info("Refused download because the source is unavailable.");
            return;
        }

        var id = (key, format);
        var refusal = IsRenderReserved(key) ? LibraryMutationGate.TrimmingNote
            : IsDeleteReserved(key) ? "the video is being deleted or imported"
            : !LibrariesAvailable() ? "required tools are missing"
            : _jobs.ContainsKey(id) ? "a job is already running"
            : _library.TryGetPresent(source, format, out _) ? "the format is already present"
            : null;
        if (refusal != null)
        {
            _loggingService.Info($"Refused download for {key} ({format}): {refusal}.");
            return;
        }

        if (_library.GetState(source) == AssetFolderState.Unverifiable)
        {
            _loggingService.Info($"Refused download for {key} ({format}): unverified identity.");
            _errors[id] = AssetLibrary.BlockedMessage;
            PostEnded(key, format, JobOutcome.Refused);
            return;
        }

        var job = new DownloadJob(source, format, quality, meta, _config.DownloadTimeoutSeconds,
            _ytDlpUpdateService.DenoDlpPath, _library, _loggingService, CreateProcess,
            current =>
            {
                if (!_disposed && _jobs.TryGetValue(id, out var running) && ReferenceEquals(current, running))
                    JobUpdated?.Invoke(key, format);
            });
        if (!_jobs.TryAdd(id, job))
        {
            _loggingService.Info($"Refused duplicate download for {key} ({format}).");
            return;
        }

        _errors.TryRemove(id, out _);
        _loggingService.Info($"Started download for {key} ({format}) at {VideoQuality.ToName(quality)}.");
        _ = Task.Run(async () =>
        {
            await _startupCleanup.ConfigureAwait(false);
            var (outcome, error) = job.Run();
            var published = outcome is JobOutcome.Published or JobOutcome.AlreadyPresent;
            if (!published) job.CleanStaging();
            if (error != null) _errors[id] = error;
            else _errors.TryRemove(id, out _);
            _jobs.TryRemove(id, out _);
            _loggingService.Info($"Download ended for {key} ({format}): {outcome}.");
            PostEnded(key, format, outcome);
            if (published) job.CleanStaging();
        });
    }

    public void Cancel(string key, Format format)
    {
        if (_jobs.TryGetValue((key, format), out var job)) job.Cancel();
    }

    private void PostEnded(string key, Format format, JobOutcome outcome)
    {
        UnityMainThreadTaskScheduler.Factory.StartNew(() =>
        {
            if (!_disposed) JobEnded?.Invoke(key, format, outcome);
        });
    }
}
