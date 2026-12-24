using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BeatSaberTheater.Sync;
using BeatSaberTheater.Sync.Trim;
using BeatSaberTheater.Util;
using BeatSaberTheater.Video.Config;
using IPA.Utilities.Async;

namespace BeatSaberTheater.Library;

internal sealed class TrimRenderProgress
{
    private float _fraction;
    private string _cancelReason = "cancelled";
    public float Fraction { get => Volatile.Read(ref _fraction); set => Volatile.Write(ref _fraction, value); }
    public string CancelReason { get => Volatile.Read(ref _cancelReason); set => Volatile.Write(ref _cancelReason, value); }
}

// The editor's probe of the parent, with the file's length and write time from probe time.
internal sealed record ParentProbe(TrimVideo Video, long Length, DateTime LastWriteUtc);

internal sealed class TrimRenderer
{
    // Shared with DownloadRegistry's startup clean: set only after a clean that ran.
    private static int _cleaned;
    internal static bool StagingCleaned => Volatile.Read(ref _cleaned) != 0;
    internal static void MarkStagingCleaned() => Interlocked.Exchange(ref _cleaned, 1);
    private readonly AssetLibrary _library;
    private readonly DownloadRegistry _registry;
    private readonly TrimFfmpeg _ffmpeg;
    private readonly LoggingService _log;

    public TrimRenderer(AssetLibrary library, DownloadRegistry registry, TrimFfmpeg ffmpeg, LoggingService log)
    {
        _library = library;
        _registry = registry;
        _ffmpeg = ffmpeg;
        _log = log;
    }

    internal async Task<ParentProbe> ProbeParent(VideoSource source, string path, CancellationToken token)
    {
        var key = source.AssetKey!;
        if (!_registry.TryReserveRender(key)) throw new SyncException("The full video is busy. Try again in a moment.");
        try
        {
            var (length, written) = Stamp(path);
            var video = await TrimPlan.Probe(Process(TrimFfmpeg.BuiltIn), path, token, ProcessLines(TrimFfmpeg.BuiltIn))
                .ConfigureAwait(false);
            return new ParentProbe(video, length, written);
        }
        finally { DownloadRegistry.ReleaseRender(key, null); }
    }

    private static (long Length, DateTime LastWriteUtc) Stamp(string path)
    {
        try
        {
            var file = new FileInfo(path);
            return file.Exists ? (file.Length, file.LastWriteTimeUtc) : (-1, default);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return (-1, default); }
    }

    internal async Task<string?> RenderAsync(VideoSource source, AssetMetadata metadata, string parentPath,
        TrimTarget[] targets, TrimPiece[]? pieces, TrimSpec? stored, double songMs, TrimRenderProgress progress,
        float playbackSpeed, Func<string, TrimSpec, string?> commit, CancellationToken token, ParentProbe? parentProbe = null)
    {
        const LibraryMutationGate.Kind gate = LibraryMutationGate.Kind.Trim;
        if (!LibraryMutationGate.TryEnter(gate))
            throw new SyncException(LibraryMutationGate.Trimming ? LibraryMutationGate.TrimmingNote :
                "The library is busy. Try again after it finishes.");
        var parent = source.AssetKey!;
        if (!_registry.TryReserveRender(parent))
        {
            LibraryMutationGate.Exit(gate);
            throw new SyncException("The full video is busy. Try again in a moment.");
        }

        string? reservedTarget = null;
        try
        {
            var result = await Task.Run(async () =>
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                var stage = Path.Combine(LibraryPaths.TrimStagingRoot, Guid.NewGuid().ToString("N"));
                try
                {
                    PrepareStaging();
                    token.ThrowIfCancellationRequested();
                    var run = Process(TrimFfmpeg.BuiltIn);
                    var runLines = ProcessLines(TrimFfmpeg.BuiltIn);
                    TrimVideo video;
                    TrimRenderPlan plan;
                    try
                    {
                        // The editor's probe still holds if the parent hasn't changed since. The repair path probes.
                        var stamp = stored == null && parentProbe != null && parentProbe.Length >= 0
                            ? Stamp(parentPath) : (Length: -1, LastWriteUtc: default(DateTime));
                        video = stamp.Length >= 0 && stamp.Length == parentProbe!.Length &&
                            stamp.LastWriteUtc == parentProbe.LastWriteUtc
                            ? parentProbe.Video
                            : await TrimPlan.Probe(run, parentPath, token, runLines).ConfigureAwait(false);
                        if (pieces != null && TrimPlan.ToTargets(pieces, songMs, video.FirstMs, video.EndMs,
                            playbackSpeed, out targets) is { } validation)
                            throw new SyncException(validation);
                        plan = await TrimPlan.Snap(run, parentPath, video, targets, pieces, token).ConfigureAwait(false);
                    }
                    catch (SyncException e) when (stored != null && e.Message != TrimFfmpeg.TooOld)
                    {
                        _log.Info($"Trim repair probe failed: {e.Message}");
                        throw new SyncException(TrimPlan.WrongParent);
                    }
                    var spec = new TrimSpec(plan.Keep);
                    if (!spec.IsValid || stored != null && !TrimRanges.Same(stored.Keep, spec.Keep))
                        throw new SyncException(stored != null ? TrimPlan.WrongParent : TrimPlan.Unsupported);
                    var key = TrimRanges.Key(parent, spec.Keep);
                    if (!await UnityMainThreadTaskScheduler.Factory.StartNew(() =>
                        !token.IsCancellationRequested && _registry.AttachRenderTarget(key)).ConfigureAwait(false))
                    {
                        token.ThrowIfCancellationRequested();
                        throw new SyncException("The trimmed video's library slot is busy.");
                    }
                    reservedTarget = key;

                    // Check the destination first: an encode that can't be published shouldn't run.
                    switch (_library.CheckTrimDestination(source, key, spec, repair: stored != null))
                    {
                        case TrimDestination.Refused: throw new SyncException(AssetLibrary.BlockedMessage);
                        case TrimDestination.InUse: throw new SyncException(AssetLibrary.TrimInUseMessage);
                        case TrimDestination.AlreadyVerified:
                            _log.Info($"Trim repair: {key} is already in the library");
                            return (Key: key, Spec: spec, Bytes: 0L, Millis: clock.ElapsedMilliseconds, Replaced: false);
                    }

                    var encoder = await TrimEncoder.Probe(_ffmpeg, TrimFfmpeg.BuiltIn, _log, token).ConfigureAwait(false);
                    var version = await _ffmpeg.Version(TrimFfmpeg.BuiltIn, token).ConfigureAwait(false);
                    var frameCount = plan.FrameCounts.Sum();
                    _log.Info($"Trim render: {parent} -> {key}, {spec.Keep.Count} pieces, {frameCount} frames, {encoder}, {version}");

                    Directory.CreateDirectory(stage);
                    var output = Path.Combine(stage, "video.mp4");
                    Task<string> Encode(string name) => _ffmpeg.Run(TrimFfmpeg.BuiltIn,
                        TrimPlan.Command(parentPath, output, video, plan, name), token, line => UpdateProgress(line, plan.DurationMs, progress));
                    try { await Encode(encoder).ConfigureAwait(false); }
                    catch (SyncException e) when (encoder != "libx264")
                    {
                        _log.Info($"Trim render: {encoder} failed; retrying with libx264. {e.Message}");
                        encoder = "libx264";
                        progress.Fraction = 0;
                        await Encode(encoder).ConfigureAwait(false);
                    }

                    var actual = await TrimPlan.Verify(run, output, plan, video, token, runLines).ConfigureAwait(false);
                    if (actual.Count != frameCount || Math.Abs(actual.DurationMs - plan.DurationMs) > video.FrameMs)
                    {
                        _log.Info(FormattableString.Invariant($"Trim verification: {actual.Count}/{frameCount} frames, {actual.DurationMs:F3}/{plan.DurationMs:F3} ms"));
                        throw new SyncException(TrimPlan.WrongLength);
                    }
                    token.ThrowIfCancellationRequested();
                    var bytes = new FileInfo(output).Length;
                    var published = _library.PublishTrim(source, key, spec, stage, (long)Math.Round(video.EndMs),
                        (int)Math.Round(plan.DurationMs / 1000), encoder, metadata, replace: stored == null);
                    if (published == PublishResult.Refused) throw new SyncException(AssetLibrary.BlockedMessage);
                    if (published == PublishResult.InUse) throw new SyncException(AssetLibrary.TrimInUseMessage);
                    if (published != PublishResult.Published && published != PublishResult.AlreadyPresent &&
                        published != PublishResult.Replaced)
                        throw new SyncException("Couldn't publish the trimmed video. See the log.");
                    if (published == PublishResult.Replaced) _log.Info($"Trim render replaced {key}");
                    return (Key: key, Spec: spec, Bytes: bytes, Millis: clock.ElapsedMilliseconds,
                        Replaced: published == PublishResult.Replaced);
                }
                finally { CleanStage(stage); }
            }, token).ConfigureAwait(false);

            var notice = await UnityMainThreadTaskScheduler.Factory.StartNew(() =>
            {
                token.ThrowIfCancellationRequested();
                return commit(result.Key, result.Spec);
            }).ConfigureAwait(false);
            progress.Fraction = 1;
            _log.Info(FormattableString.Invariant($"Trim render done in {result.Millis} ms, {result.Bytes / 1048576.0:F1} MB"));
            return notice;
        }
        catch (OperationCanceledException)
        {
            _log.Info($"Trim render cancelled ({progress.CancelReason})");
            throw;
        }
        catch (Exception e)
        {
            _log.Info($"Trim render failed: {e.Message}");
            throw;
        }
        finally
        {
            DownloadRegistry.ReleaseRender(parent, reservedTarget);
            LibraryMutationGate.Exit(gate);
        }
    }

    private TrimPlan.Run Process(string ffmpeg) => (args, token) => _ffmpeg.Run(ffmpeg, args, token);

    private TrimPlan.RunLines ProcessLines(string ffmpeg) =>
        (args, stderrLine, token) => _ffmpeg.Run(ffmpeg, args, token, stderrLine: stderrLine);

    private static void UpdateProgress(string line, double lengthMs, TrimRenderProgress progress)
    {
        var equals = line.IndexOf('=');
        if (equals < 0) return;
        var key = line.Substring(0, equals);
        // Both names report microseconds, including the misleading out_time_ms in FFmpeg 4.3.
        if ((key == "out_time_us" || key == "out_time_ms") &&
            long.TryParse(line.Substring(equals + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out var microseconds))
            progress.Fraction = Math.Max(progress.Fraction, (float)Math.Max(0, Math.Min(1, microseconds / (1000 * lengthMs))));
    }

    private void PrepareStaging()
    {
        var root = LibraryPaths.TrimStagingRoot;
        Directory.CreateDirectory(root);
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            throw new SyncException("The trim staging folder is a link.");
        if (StagingCleaned) return;
        foreach (var folder in Directory.EnumerateDirectories(root)) CleanStage(folder, _log);
        MarkStagingCleaned();
    }

    private void CleanStage(string path) => CleanStage(path, _log);

    internal static void CleanStage(string path, LoggingService log)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0);
        }
        catch (Exception e) { log.Warn($"Could not clean trim staging {path}: {e.Message}"); }
    }
}
