using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BeatSaberTheater.Sync;
using BeatSaberTheater.Sync.Trim;
using BeatSaberTheater.Util;

namespace BeatSaberTheater.Library;

internal sealed class TrimFfmpeg
{
    internal const string TooOld = "Trimming needs FFmpeg 5.1 or newer. Update FFmpeg in BSManager, then restart the game.";
    private readonly LoggingService _log;

    public TrimFfmpeg(LoggingService log) => _log = log;
    internal static string BuiltIn => Path.Combine(TheaterFileHelpers.TheaterLibsPath, "ffmpeg.exe");

    private static readonly Dictionary<(string Path, long Size, long Modified), string> VersionCache = new();

    internal async Task<string> Version(string ffmpeg, CancellationToken token)
    {
        var file = new FileInfo(ffmpeg);
        var stamp = (file.FullName, file.Length, file.LastWriteTimeUtc.Ticks);
        lock (VersionCache) if (VersionCache.TryGetValue(stamp, out var cached)) return cached;
        var result = await Run(ffmpeg, "-version", token, timeoutSeconds: 15).ConfigureAwait(false);
        var version = result.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault(line => line.StartsWith("ffmpeg version", StringComparison.Ordinal)) ?? "";
        lock (VersionCache) VersionCache[stamp] = version;
        return version;
    }

    // Process ownership lives on the worker. The cancellation callback never blocks Unity to terminate a job.
    // With stderrLine, stderr goes to it line by line and only its last few KB are kept for error messages.
    internal Task<string> Run(string path, string args, CancellationToken token,
        Action<string>? progress = null, int timeoutSeconds = 0, Action<string>? stderrLine = null) => Task.Run(async () =>
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (timeoutSeconds > 0) timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        var ct = timeout.Token;
        ct.ThrowIfCancellationRequested();
        using var group = new JobProcessGroup(_log);
        var process = new Process
        {
            StartInfo = new ProcessStartInfo(path, args)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true
            }
        };
        group.Start(process);
        var error = ReadError(process.StandardError, stderrLine);
        var output = ReadOutput(process.StandardOutput, progress);
        var drained = Task.WhenAll(error, output);
        var stop = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = ct.Register(() => stop.TrySetResult(true));
        if (await Task.WhenAny(drained, stop.Task).ConfigureAwait(false) != drained) group.Terminate();
        await drained.ConfigureAwait(false);
        if (!process.WaitForExit(15000))
        {
            group.Terminate();
            throw new SyncException("ffmpeg did not exit after closing its output.");
        }
        token.ThrowIfCancellationRequested();
        if (ct.IsCancellationRequested) throw new SyncException("ffmpeg timed out.");
        if (process.ExitCode != 0)
        {
            if (error.Result.Contains("Unrecognized option 'fps_mode'")) throw new SyncException(TooOld);
            var detail = error.Result.Trim();
            if (detail.Length > 2400) detail = detail.Substring(detail.Length - 2400);
            throw new SyncException($"ffmpeg failed (exit {process.ExitCode}): {detail}");
        }
        return error.Result + "\n" + output.Result;
    }, token);

    private static async Task<string> ReadError(StreamReader reader, Action<string>? stderrLine)
    {
        if (stderrLine == null) return await reader.ReadToEndAsync().ConfigureAwait(false);
        const int keep = 4096;
        var tail = new StringBuilder();
        while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            stderrLine(line);
            tail.Append(line).Append('\n');
            if (tail.Length > 2 * keep) tail.Remove(0, tail.Length - keep);
        }

        if (tail.Length > keep) tail.Remove(0, tail.Length - keep);
        return tail.ToString();
    }

    private static async Task<string> ReadOutput(StreamReader reader, Action<string>? progress)
    {
        if (progress == null) return await reader.ReadToEndAsync().ConfigureAwait(false);
        while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line) progress(line);
        return "";
    }
}

internal static class TrimEncoder
{
    private static readonly Dictionary<(string Path, long Size, long Modified), string> Cache = new();

    internal static async Task<string> Probe(TrimFfmpeg tool, string path, LoggingService log, CancellationToken token)
    {
        var file = new FileInfo(path);
        var stamp = (file.FullName, file.Length, file.LastWriteTimeUtc.Ticks);
        lock (Cache) if (Cache.TryGetValue(stamp, out var cached)) return cached;
        foreach (var name in TrimPlan.Encoders)
        {
            try { await tool.Run(path, TrimPlan.EncoderProbe(name), token, timeoutSeconds: 15).ConfigureAwait(false); }
            catch (SyncException) { continue; }
            lock (Cache) Cache[stamp] = name;
            log.Info($"Trim encoder: {name} ({path})");
            return name;
        }
        throw new SyncException("No H.264 encoder passed the ffmpeg probe.");
    }
}
