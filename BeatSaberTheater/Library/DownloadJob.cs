using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BeatSaberTheater.Settings;
using BeatSaberTheater.Util;
using IPA.Utilities.Async;
using Format = BeatSaberTheater.Settings.VideoFormats.Format;

namespace BeatSaberTheater.Library;

internal sealed class DownloadJob
{
    private static readonly Regex DownloadProgress = new(@"(?<percentage>\d+\.?\d*)%", RegexOptions.CultureInvariant);
    private static readonly Regex TimeProgress = new(@"^out_time_us=(?<micros>\d+)$", RegexOptions.CultureInvariant);
    private readonly VideoSource _source;
    private readonly Format _format;
    private readonly VideoQuality.Mode _quality;
    private readonly AssetMetadata _metadata;
    private readonly TimeSpan _timeout;
    private readonly string _deno;
    private readonly AssetLibrary _library;
    private readonly LoggingService _log;
    private readonly Func<string, string?, Process> _createYtDlp;
    private readonly Action<DownloadJob> _updated;
    private string? _staging;
    private JobSnapshot _snapshot = new(JobPhase.Preparing);
    private int _updatePending;
    // Running -> cancelling or publishing/finished. Cancellation and publication cannot both win.
    private int _terminalGate;
    private const int Cancelling = 1;
    private const int PublishingOrFinished = 2;

    public DownloadJob(VideoSource source, Format format, VideoQuality.Mode quality, AssetMetadata metadata,
        int timeoutSeconds, string deno, AssetLibrary library, LoggingService log,
        Func<string, string?, Process> createYtDlp, Action<DownloadJob> updated)
    {
        _source = source;
        _format = format;
        _quality = quality;
        _metadata = metadata;
        _timeout = TimeSpan.FromSeconds(timeoutSeconds);
        _deno = deno;
        _library = library;
        _log = log;
        _createYtDlp = createYtDlp;
        _updated = updated;
    }

    public JobSnapshot Snapshot => Volatile.Read(ref _snapshot);
    private bool IsCancelling => Volatile.Read(ref _terminalGate) == Cancelling;

    public void Cancel()
    {
        if (Interlocked.CompareExchange(ref _terminalGate, Cancelling, 0) == 0)
            SetPhase(JobPhase.Cancelling);
    }

    public (JobOutcome Outcome, string? Error) Run()
    {
        try
        {
            using var group = new JobProcessGroup(_log);
            return RunStages(group);
        }
        catch (Exception e)
        {
            _log.Error(e);
            return Finish(JobOutcome.Failed, "Unknown error. See log for details.");
        }
    }

    private (JobOutcome, string?) RunStages(JobProcessGroup group)
    {
        if (IsCancelling) return Finish(JobOutcome.Cancelled);
        var url = JobProcessGroup.QuoteArg(_source.DownloadUrl!);
        var deno = " --js-runtimes " + JobProcessGroup.QuoteArg("deno:" + _deno);
        const string common = " --no-playlist --no-cache-dir --socket-timeout 10";
        var nativeSelector = JobProcessGroup.QuoteArg(VideoQuality.ToYoutubeDLVp9Format(_quality));
        var nativeVp9 = false;
        if (_format == Format.Vp9)
        {
            var probe = _createYtDlp($"{url} --simulate -f {nativeSelector}{common}{deno}", null);
            var exit = RunProcess(group, probe, TimeSpan.FromSeconds(30), out _, null);
            if (IsCancelling) return Finish(JobOutcome.Cancelled);
            if (exit == null) group.ReopenAfterProbeTimeout();
            nativeVp9 = exit == 0;
            _log.Debug($"VP9 probe selected {(nativeVp9 ? "native VP9" : "conversion")}.");
        }

        var convert = _format == Format.Webm || (_format == Format.Vp9 && !nativeVp9);
        var selector = nativeVp9 ? nativeSelector : JobProcessGroup.QuoteArg(VideoQuality.ToYoutubeDLFormat(_source, _quality));
        var mediaName = convert ? "source.mp4" : "video.mp4";
        var extra = nativeVp9 ? " --merge-output-format mp4" : _format == Format.Mp4 ? " --recode-video mp4" : "";
        var libs = TheaterFileHelpers.TheaterLibsPath;
        SetPhase(JobPhase.Downloading);
        var timer = Stopwatch.StartNew();
        _staging = Path.Combine(LibraryPaths.StagingRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_staging);
        var arguments = $"{url} -f {selector} -o {mediaName}{common} --no-part --no-mtime{deno}" +
            $" --ffmpeg-location {JobProcessGroup.QuoteArg(libs)}{extra}";
        var download = _createYtDlp(arguments, _staging);
        var downloadExit = RunProcess(group, download, _timeout - timer.Elapsed, out var stderr, ParseDownloadProgress);
        if (downloadExit != 0) return ProcessFailed(downloadExit, stderr);

        if (convert)
        {
            if (IsCancelling) return Finish(JobOutcome.Cancelled);
            SetPhase(JobPhase.Converting);
            mediaName = _format == Format.Vp9 ? "out.vp9.mp4" : "out.webm";
            var codecs = _format == Format.Vp9
                ? "-c:v libvpx-vp9 -crf 10 -b:v 4M -quality realtime -cpu-used 8 -row-mt 1 -c:a aac"
                : "-c:v libvpx -crf 10 -b:v 4M -quality realtime -cpu-used 8 -c:a libvorbis";
            var converter = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = Path.Combine(libs, "ffmpeg.exe"),
                    Arguments = $"-nostdin -y -i source.mp4 -progress pipe:1 {codecs} {mediaName}",
                    WorkingDirectory = _staging,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                }
            };
            var conversionExit = RunProcess(group, converter, _timeout - timer.Elapsed, out stderr, ParseConversionProgress);
            if (conversionExit != 0) return ProcessFailed(conversionExit, stderr);
        }

        if (Interlocked.CompareExchange(ref _terminalGate, PublishingOrFinished, 0) != 0)
            return (JobOutcome.Cancelled, null);
        return _library.Publish(_source, _format, Path.Combine(_staging, mediaName), _metadata) switch
        {
            PublishResult.Published => (JobOutcome.Published, null),
            PublishResult.AlreadyPresent => (JobOutcome.AlreadyPresent, null),
            PublishResult.Refused => (JobOutcome.Refused, AssetLibrary.BlockedMessage),
            _ => (JobOutcome.Failed, "Download produced no file.")
        };
    }

    private int? RunProcess(JobProcessGroup group, Process process, TimeSpan timeout, out string stderr, Action<string>? parse)
    {
        stderr = "";
        if (IsCancelling || timeout <= TimeSpan.Zero)
        {
            process.Dispose();
            return null;
        }

        var outputDrained = 0;
        var errorDrained = 0;
        var errors = new StringBuilder();
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data == null) { Volatile.Write(ref outputDrained, 1); return; }
            _log.Debug(e.Data);
            parse?.Invoke(e.Data);
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data == null) { Volatile.Write(ref errorDrained, 1); return; }
            _log.Debug(e.Data);
            lock (errors) errors.AppendLine(e.Data);
        };

        group.Start(process);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        // Watch the pipe EOFs as well as the root process. A child can keep a redirected pipe open.
        var timer = Stopwatch.StartNew();
        while (true)
        {
            if (IsCancelling || timer.Elapsed >= timeout)
            {
                // Probe expiry falls back to H.264. A real download or conversion expiry ends the job.
                if (parse != null) SetPhase(JobPhase.Cancelling);
                group.Terminate();

                var cancelTimer = Stopwatch.StartNew();
                var drained = false;
                while (cancelTimer.ElapsedMilliseconds < 10000)
                {
                    if (!process.WaitForExit(100)) continue;
                    if (Volatile.Read(ref outputDrained) == 1 && Volatile.Read(ref errorDrained) == 1)
                    {
                        drained = true;
                        break;
                    }

                    // WaitForExit returns immediately once the root process has exited.
                    Thread.Sleep(25);
                }

                if (!drained) _log.Warn("Download process streams did not close after cancel; continuing");
                // The stderr callback can still be appending if the drain timed out.
                lock (errors) stderr = errors.ToString();
                return null;
            }

            if (!process.WaitForExit(100)) continue;
            if (Volatile.Read(ref outputDrained) == 1 && Volatile.Read(ref errorDrained) == 1) break;
            Thread.Sleep(25);
        }

        process.WaitForExit();
        stderr = errors.ToString();
        return process.ExitCode;
    }

    private (JobOutcome, string?) ProcessFailed(int? exit, string stderr)
    {
        if (IsCancelling) return Finish(JobOutcome.Cancelled);
        if (exit == null)
        {
            SetPhase(JobPhase.Cancelling);
            return Finish(JobOutcome.TimedOut, "Download timed out.");
        }

        _log.Error($"Download process exited with code {exit}:{System.Environment.NewLine}{stderr}");
        return Finish(JobOutcome.Failed, ShortenErrorMessage(stderr));
    }

    private (JobOutcome, string?) Finish(JobOutcome outcome, string? error = null)
    {
        return Interlocked.Exchange(ref _terminalGate, PublishingOrFinished) == Cancelling
            ? (JobOutcome.Cancelled, null)
            : (outcome, error);
    }

    public void CleanStaging()
    {
        if (_staging == null) return;
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                if (Directory.Exists(_staging)) Directory.Delete(_staging, true);
                return;
            }
            catch (Exception e)
            {
                if (attempt == 3) _log.Warn($"Could not clear download staging {_staging}: {e}");
                else Thread.Sleep(200);
            }
        }
    }

    private void SetPhase(JobPhase phase) => UpdateSnapshot(snapshot =>
        new JobSnapshot(phase, snapshot.Progress, snapshot.ConvertingPercent));

    private void ParseDownloadProgress(string line)
    {
        var match = DownloadProgress.Match(line);
        if (match.Success && float.TryParse(match.Groups["percentage"].Value, NumberStyles.Float,
                CultureInfo.InvariantCulture, out var percentage))
        {
            UpdateSnapshot(snapshot => new JobSnapshot(snapshot.Phase, Math.Min(1f, percentage / 100f)));
        }
        else if (line.Contains("Converting video")) SetPhase(JobPhase.Converting);
        else if (line.Contains("[download]"))
        {
            if (line.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)) SetPhase(JobPhase.DownloadingVideo);
            else if (line.EndsWith(".m4a", StringComparison.OrdinalIgnoreCase)) SetPhase(JobPhase.DownloadingAudio);
            else SetPhase(JobPhase.Downloading);
        }
    }

    private void ParseConversionProgress(string line)
    {
        if (_metadata.Duration <= 0) return;
        var match = TimeProgress.Match(line);
        if (match.Success && long.TryParse(match.Groups["micros"].Value, out var micros))
        {
            var percent = Math.Min(100f, micros / (_metadata.Duration * 10000f));
            UpdateSnapshot(snapshot => new JobSnapshot(snapshot.Phase, snapshot.Progress, percent));
        }
    }

    private void UpdateSnapshot(Func<JobSnapshot, JobSnapshot> change)
    {
        JobSnapshot current;
        JobSnapshot next;
        do
        {
            current = Snapshot;
            if (current.Phase == JobPhase.Cancelling) return;
            next = change(current);
            if (next.Phase == current.Phase && next.Progress == current.Progress &&
                next.ConvertingPercent == current.ConvertingPercent) return;
        } while (Interlocked.CompareExchange(ref _snapshot, next, current) != current);

        if (Interlocked.Exchange(ref _updatePending, 1) == 0) _ = PostUpdate();
    }

    private async Task PostUpdate()
    {
        // The pending flag stays set until the main thread consumes the latest snapshot.
        await Task.Delay(100).ConfigureAwait(false);
        await UnityMainThreadTaskScheduler.Factory.StartNew(() =>
        {
            Interlocked.Exchange(ref _updatePending, 0);
            _updated(this);
        });
    }

    private static string ShortenErrorMessage(string raw)
    {
        if (raw.Contains("The uploader has not made this video available in your country"))
            return "Video is geo-restricted";
        if (raw.Contains("Sign in to confirm your age"))
            return "Video is age-restricted";
        var line = Regex.Match(raw, @"(?m)^ERROR: \[(?<type>[^\]]+)\]");
        var type = line.Success ? line.Groups["type"].Value.FirstCharToUpper() : "Unknown";
        return $"{type} error. See log for details.";
    }
}
