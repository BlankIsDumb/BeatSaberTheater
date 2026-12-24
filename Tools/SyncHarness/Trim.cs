using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BeatSaberTheater.Sync;
using BeatSaberTheater.Sync.Trim;

namespace SyncHarness;

internal static class Trim
{
    private static async Task<string> ProcessAsync(string ffmpeg, string args, CancellationToken token,
        bool printProgress = false)
    {
        token.ThrowIfCancellationRequested();
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(ffmpeg, args)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true
            }
        };
        process.Start();
        using var registration = token.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        });
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEndAsync();
        await Task.WhenAll(error, output).ConfigureAwait(false);
        process.WaitForExit();
        token.ThrowIfCancellationRequested();
        if (process.ExitCode != 0) throw new SyncException($"ffmpeg exited {process.ExitCode}\n{error.Result}");
        if (printProgress)
            Console.WriteLine(output.Result.Split('\n').LastOrDefault(line => line.StartsWith("out_time=", StringComparison.Ordinal)));
        return error.Result + "\n" + output.Result;
    }

    private static async Task<string> SelectEncoder(string ffmpeg, string encoder, CancellationToken token)
    {
        if (encoder == "x264") return "libx264";
        if (encoder is "nvenc" or "amf" or "qsv") return "h264_" + encoder;
        if (encoder != "auto") throw new ArgumentException("--encoder must be auto, nvenc, amf, qsv or x264.");
        foreach (var name in TrimPlan.Encoders)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                await ProcessAsync(ffmpeg, TrimPlan.EncoderProbe(name), timeout.Token).ConfigureAwait(false);
                return name;
            }
            catch (SyncException) { }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        }
        throw new SyncException("No H.264 encoder passed the probe.");
    }

    public static async Task<int> RunAsync(string ffmpeg, string song, string source, float speed, string? output,
        string encoder, CancellationToken token)
    {
        var result = await AutoTrim.AnalyzeAsync(ffmpeg, song, source, speed, token);
        Report.PrintTrim(result);
        if (result.Pieces == null)
        {
            Console.WriteLine("No valid Auto plan.");
            return 1;
        }

        var passed = await AlignChecks(ffmpeg, song, source, speed, result, token);
        TrimPlan.Run run = (args, ct) => ProcessAsync(ffmpeg, args, ct);
        var video = await TrimPlan.Probe(run, source, token);
        var error = TrimPlan.ToTargets(result.Pieces, result.Analysis.SongSeconds * 1000, video.FirstMs, video.EndMs,
            speed, out var targets);
        if (error != null) throw new SyncException(error);
        var plan = await TrimPlan.Snap(run, source, video, targets, result.Pieces, token);
        passed &= RoundTrip(result.Pieces, targets, plan, video, speed);
        if (output != null)
        {
            var repaired = await TrimPlan.Snap(run, source, video,
                plan.Keep.Select(range => new TrimTarget(range.StartMs, range.EndMs)).ToArray(), null, token);
            var exact = TrimRanges.Same(plan.Keep, repaired.Keep) && plan.Frames.SequenceEqual(repaired.Frames);
            Console.WriteLine($"Repair matched the same stored ranges and source frames {Status(exact)}");
            passed &= exact;
            output = OutputPath(output);
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            passed &= await Render(ffmpeg, source, output, video, plan, await SelectEncoder(ffmpeg, encoder, token), token,
                fallback: encoder == "auto");
            if (video.SampleRate > 0)
                passed &= await Audio(ffmpeg, song, source, output, speed, video, plan, result.Pieces,
                    result.Analysis.SongSeconds * 1000, token);
            else Console.WriteLine("Audio check skipped (no audio).");
        }
        Console.WriteLine(passed ? "OVERALL PASS" : "OVERALL FAIL");
        return passed ? 0 : 1;
    }

    // From Auto's plan 1, misplace each cut (offset +3700 ms, cut -2300 ms) and run Align; it must find Auto's jump
    // again. With the offset +40000 ms instead, it must refuse.
    private static async Task<bool> AlignChecks(string ffmpeg, string song, string source, float speed,
        AutoTrimResult result, CancellationToken token)
    {
        var pieces = result.Pieces!;
        var pass = true;
        for (var k = 1; k < pieces.Length; k++)
        {
            var auto = pieces[k];
            var (_, autoScore, plateau) = result.Cuts[k - 1];
            var shared = k - 1 < result.Shared.Count ? result.Shared[k - 1] : null;

            var moved = (TrimPiece[])pieces.Clone();
            moved[k] = new TrimPiece(auto.SongStartMs - 2300, auto.OffsetMs + 3700);
            var aligned = await AutoTrim.AlignCutAsync(ffmpeg, song, source, speed, moved, k, token);
            var offsetOk = aligned.Ok && Math.Abs(aligned.OffsetMs - auto.OffsetMs) <= 20;
            var distance = Math.Abs(aligned.SongStartMs - auto.SongStartMs);
            var rule = !aligned.Ok ? "refused" : distance <= 100 ? "within 100 ms" : distance <= plateau / 2 ? "inside the plateau" :
                shared is { } span && aligned.SongStartMs >= span.StartMs - 1000 && aligned.SongStartMs <= span.EndMs + 1000 &&
                aligned.CutScore >= autoScore - 0.003 ? "inside the shared stretch, score not lower" : null;
            var ok = offsetOk && rule != null && rule != "refused";
            pass &= ok;
            Console.WriteLine($"Align cut {k} (+3700 ms offset, -2300 ms cut): {(aligned.Ok ? "aligned" : "refused (" + aligned.Reason + ")")}, " +
                $"offset {aligned.OffsetMs:F0}/{auto.OffsetMs:F0} ms, cut {aligned.SongStartMs / 1000:F2}/{auto.SongStartMs / 1000:F2} s " +
                $"({rule ?? "too far"}), jump score {aligned.JumpScore:F4}, cut score {aligned.CutScore:F4}/{autoScore:F4} {Status(ok)}");

            moved[k] = new TrimPiece(auto.SongStartMs - 2300, auto.OffsetMs + 40000);
            var wrong = await AutoTrim.AlignCutAsync(ffmpeg, song, source, speed, moved, k, token);
            pass &= !wrong.Ok;
            Console.WriteLine($"Align cut {k} (+40000 ms offset, -2300 ms cut): {(wrong.Ok ? "aligned" : "refused (" + wrong.Reason + ")")}, " +
                $"jump score {wrong.JumpScore:F4} {Status(!wrong.Ok)}");
        }
        return pass;
    }

    private static bool RoundTrip(TrimPiece[] pieces, TrimTarget[] targets, TrimRenderPlan plan, TrimVideo video, float speed)
    {
        var reconstructed = TrimPlan.FromKeep(plan.Keep, pieces[0].OffsetMs, speed, video.FrameMs);
        var pass = true;
        for (var i = 0; i < reconstructed.Length; i++)
        {
            var before = pieces[i];
            var after = reconstructed[i];
            var ok = Math.Abs(before.OffsetMs - after.OffsetMs) <= video.FrameMs / 2 + 1 &&
                Math.Abs(before.SongStartMs - after.SongStartMs) <= (video.FrameMs + 1) / speed;
            pass &= ok;
            Console.WriteLine($"Piece {i + 1}: {before.SongStartMs:F2}/{before.OffsetMs:F2} ms; " +
                $"target {targets[i].Start:F3}–{targets[i].End:F3}; keep {plan.Keep[i].StartMs}–{plan.Keep[i].EndMs}; " +
                $"round trip {after.SongStartMs:F2}/{after.OffsetMs:F2} ms {Status(ok)}");
        }
        return pass;
    }

    private static async Task<bool> Render(string ffmpeg, string source, string output, TrimVideo video,
        TrimRenderPlan plan, string encoder, CancellationToken token, bool fallback = true)
    {
        var args = TrimPlan.Command(source, output, video, plan, encoder);
        Console.WriteLine($"Encoder {encoder}\n{args}");
        var clock = Stopwatch.StartNew();
        try { await ProcessAsync(ffmpeg, args, token, true); }
        catch (SyncException) when (fallback && encoder != "libx264")
        {
            Console.WriteLine("Hardware render failed, retrying with libx264.");
            clock.Restart();
            await ProcessAsync(ffmpeg, TrimPlan.Command(source, output, video, plan, "libx264"), token, true);
        }
        Console.WriteLine(FormattableString.Invariant(
            $"Encoded in {clock.Elapsed.TotalSeconds:F1} s, {new FileInfo(output).Length / 1048576.0:F1} MB"));
        var info = await TrimPlan.Verify((args, ct) => ProcessAsync(ffmpeg, args, ct), output, plan, video, token);
        var pass = info.Count == plan.FrameCounts.Sum() && Math.Abs(info.DurationMs - plan.DurationMs) <= video.FrameMs;
        Console.WriteLine($"Frames {info.Count}/{plan.FrameCounts.Sum()}, length {info.DurationMs:F3}/{plan.DurationMs:F3} ms {Status(pass)}");
        var expected = 0.0;
        for (var i = 0; i < info.Joins.Length; i++)
        {
            expected += plan.Frames[i].End - plan.Frames[i].Start;
            var ok = Math.Abs(info.Joins[i] - expected) <= 1;
            pass &= ok;
            Console.WriteLine($"Join {i + 1}: {info.Joins[i]:F3}/{expected:F3} ms {Status(ok)}");
        }
        return pass;
    }

    private static async Task<bool> Audio(string ffmpeg, string song, string source, string output, float speed,
        TrimVideo video, TrimRenderPlan plan, TrimPiece[] pieces, double songLength, CancellationToken token)
    {
        var (analysis, songEnvelope, videoEnvelope) = await SyncAnalyzer.AnalyzeEnvelopesAsync(ffmpeg, song, output, speed, token);
        var tolerance = video.FrameMs / 2 + 10;
        var expected = pieces[0].OffsetMs - plan.Frames[0].Start;
        var cuts = TrimPlan.FromKeep(plan.Keep, pieces[0].OffsetMs, speed, video.FrameMs);
        var pass = true;
        foreach (var slice in analysis.Slices.Where(slice => slice.Valid &&
            slice.EndSeconds - slice.StartSeconds >= 19.999 &&
            !cuts.Skip(1).Any(c => slice.StartSeconds * 1000 < c.SongStartMs && slice.EndSeconds * 1000 > c.SongStartMs)))
        {
            var ok = Math.Abs(slice.OffsetMs - expected) <= tolerance;
            pass &= ok;
            Console.WriteLine($"Slice {slice.StartSeconds:F2}–{slice.EndSeconds:F2} s: {slice.OffsetMs:F2}/{expected:F2} ms {Status(ok)}");
        }

        var squares = SyncAnalyzer.PrefixSquares(songEnvelope, token);
        var correlation = new SyncAnalyzer.Correlation(songEnvelope.Length, videoEnvelope, token);
        string? lossless = null;
        try
        {
            for (var i = 0; i < cuts.Length; i++)
            {
                var endMs = i + 1 < cuts.Length ? cuts[i + 1].SongStartMs : songLength;
                if (endMs - cuts[i].SongStartMs < 7000)
                {
                    // The production encoder is lossy. Run the identical filter graph losslessly for exact frame identity.
                    if (lossless == null)
                    {
                        lossless = Path.ChangeExtension(output, ".framemd5.mkv");
                        await ProcessAsync(ffmpeg, TrimPlan.Command(source, lossless, video, plan, "libx264", lossless: true), token);
                    }
                    pass &= await FrameIdentity(ffmpeg, source, lossless, video, plan, i, token);
                    continue;
                }
                // Exclude the opening dark lead-in and any unavailable frames at the end of the file.
                var startMs = Math.Max(cuts[i].SongStartMs, -expected / speed);
                var stopMs = Math.Min(endMs, videoEnvelope.Length * 10 - expected / speed);
                var start = (int)Math.Ceiling((startMs + 500) / 10);
                var stop = Math.Min(songEnvelope.Length, (int)Math.Floor((stopMs - 500) / 10));
                var length = stop - start;
                var scores = correlation.Score(songEnvelope, squares, start, length, length - 10, token);
                var peak = SyncAnalyzer.FindBest(scores, null, token);
                var lag = peak < 0 ? double.NaN : SyncAnalyzer.ToOffsetMs(
                    SyncAnalyzer.Refine(scores, peak) - (length - 1 + start), speed);
                var score = peak < 0 ? 0 : scores[peak];
                var ok = score >= 0.6 && Math.Abs(lag - expected) <= tolerance;
                pass &= ok;
                Console.WriteLine($"Piece {i + 1} audio: {lag:F2}/{expected:F2} ms, score {score:F4} {Status(ok)}");
            }
        }
        finally { if (lossless != null) File.Delete(lossless); }

        // Sample level: 4 s of the render, 20 s into piece 1, against the same source moment.
        if (plan.Frames[0].End - plan.Frames[0].Start >= 25000)
        {
            var sourceAudio = await DecodePcm(ffmpeg, source, plan.Frames[0].Start / 1000 + 25, output + ".source.f32", token);
            var renderAudio = await DecodePcm(ffmpeg, output, 25, output + ".render.f32", token);
            var delay = SampleDelayMs(sourceAudio, (int)Math.Round((plan.Frames[0].Start + 20000) * video.SampleRate / 1000),
                renderAudio, (int)Math.Round(20000.0 * video.SampleRate / 1000), 4 * video.SampleRate, video.SampleRate);
            Console.WriteLine($"Piece 1 sample-level audio delay (render minus source, 4 s at 20 s): {delay:+0.000;-0.000} ms");
            // Self-check of the measurement: the source against itself read 5 ms later must come out at -5 ms.
            var sourceStart = (int)Math.Round((plan.Frames[0].Start + 20000) * video.SampleRate / 1000);
            var check = SampleDelayMs(sourceAudio, sourceStart, sourceAudio, sourceStart + video.SampleRate / 200,
                4 * video.SampleRate, video.SampleRate);
            Console.WriteLine($"  (self-check: the source shifted 5 ms earlier reads {check:+0.000;-0.000} ms)");
        }
        return pass;
    }

    // Mono float PCM at the file's own rate, on the media timeline (sample 0 at time 0).
    private static async Task<float[]> DecodePcm(string ffmpeg, string file, double seconds, string temp,
        CancellationToken token)
    {
        await ProcessAsync(ffmpeg, $"-v error -nostdin -y -i {TrimPlan.Quote(file)} -map 0:a:0 -ac 1 " +
            $"-af aresample=async=1:first_pts=0 -t {seconds.ToString("0.000", CultureInfo.InvariantCulture)} " +
            $"-f f32le -c:a pcm_f32le {TrimPlan.Quote(temp)}", token);
        try
        {
            var bytes = File.ReadAllBytes(temp);
            var samples = new float[bytes.Length / 4];
            Buffer.BlockCopy(bytes, 0, samples, 0, samples.Length * 4);
            return samples;
        }
        finally { File.Delete(temp); }
    }

    // How much later the render's content plays than the source's, by cross-correlation over ±50 ms.
    private static double SampleDelayMs(float[] source, int sourceStart, float[] render, int renderStart, int length,
        int rate)
    {
        var maxLag = rate / 20;
        var scores = new double[2 * maxLag + 1];
        var best = 0;
        for (var i = 0; i < scores.Length; i++)
        {
            var lag = i - maxLag;
            double sum = 0;
            for (var n = 0; n < length; n++)
            {
                var s = sourceStart + n + lag;
                var r = renderStart + n;
                if (s < 0 || s >= source.Length || r >= render.Length) continue;
                sum += source[s] * render[r];
            }
            scores[i] = sum;
            if (sum > scores[best]) best = i;
        }
        var shift = 0.0;
        if (best > 0 && best < scores.Length - 1)
        {
            var denominator = scores[best - 1] - 2 * scores[best] + scores[best + 1];
            if (denominator < 0) shift = 0.5 * (scores[best - 1] - scores[best + 1]) / denominator;
        }
        // render[n] matches source[n + lag]: content that plays at n in the render plays at n + lag in the source.
        return -(best - maxLag + shift) * 1000.0 / rate;
    }

    // §8.1: the frame count in both binaries, and a repair across binaries.
    public static async Task<int> CrossAsync(string first, string second, string song, string source,
        CancellationToken token)
    {
        var pass = true;
        var videos = new TrimVideo[2];
        var binaries = new[] { first, second };
        for (var i = 0; i < 2; i++)
        {
            var log = await ProcessAsync(binaries[i], $"-hide_banner -nostdin -i {TrimPlan.Quote(source)} -map 0:v:0 -fps_mode passthrough -f null -", token);
            var counted = System.Text.RegularExpressions.Regex.Matches(log, @"frame=\s*(\d+)");
            var frames = counted.Count == 0 ? -1 : int.Parse(counted[counted.Count - 1].Groups[1].Value, CultureInfo.InvariantCulture);
            videos[i] = await TrimPlan.Probe((args, ct) => ProcessAsync(binaries[i], args, ct), source, token);
            var decodedEnd = videos[i].FirstMs + frames * videos[i].FrameMs;
            var matches = Math.Abs(decodedEnd - videos[i].EndMs) <= 1;
            pass &= matches;
            Console.WriteLine($"{binaries[i]}: {frames} decoded frames (end {decodedEnd:F3} ms), probed videoEnd {videos[i].EndMs:F3} ms " +
                $"{Status(matches)}");
        }
        Console.WriteLine(Math.Abs(videos[0].EndMs - videos[1].EndMs) <= 1
            ? "Both binaries see the same last frame."
            : $"The binaries disagree on the last frame by {videos[0].EndMs - videos[1].EndMs:F3} ms.");

        for (var direction = 0; direction < 2; direction++)
        {
            var maker = binaries[direction];
            var repairer = binaries[1 - direction];
            var made = videos[direction];
            var repaired = videos[1 - direction];
            Console.WriteLine($"Plan with {maker}, repair with {repairer}:");
            var auto = await AutoTrim.AnalyzeAsync(maker, song, source, 1, token);
            if (auto.Pieces == null) throw new SyncException("No Auto plan.");
            var error = TrimPlan.ToTargets(auto.Pieces, auto.Analysis.SongSeconds * 1000, made.FirstMs, made.EndMs, 1, out var targets);
            if (error != null) throw new SyncException(error);
            var plan = await TrimPlan.Snap((args, ct) => ProcessAsync(maker, args, ct), source, made, targets, auto.Pieces, token);
            pass &= await RepairCheck("Auto plan", plan.Keep.ToArray(), repairer, source, repaired, token);

            // The same plan with its last range ending at the maker's video end.
            var atEnd = plan.Keep.ToArray();
            atEnd[atEnd.Length - 1] = new TrimRange(atEnd[atEnd.Length - 1].StartMs, (long)Math.Round(made.EndMs));
            pass &= await RepairCheck("last range at the maker's videoEnd", atEnd, repairer, source, repaired, token);

            // The reported case: the maker saw one more frame than the repairer.
            var oneMore = plan.Keep.ToArray();
            oneMore[oneMore.Length - 1] = new TrimRange(oneMore[oneMore.Length - 1].StartMs,
                (long)Math.Round(repaired.EndMs + repaired.FrameMs));
            pass &= await RepairCheck("last range one frame past the repairer's videoEnd", oneMore, repairer, source,
                repaired, token);

            // Two frames past the tolerance must be refused.
            var beyond = plan.Keep.ToArray();
            beyond[beyond.Length - 1] = new TrimRange(beyond[beyond.Length - 1].StartMs,
                (long)Math.Round(repaired.EndMs + repaired.FrameMs + 1 + 2 * repaired.FrameMs));
            var refused = false;
            try { await TrimPlan.Snap((args, ct) => ProcessAsync(repairer, args, ct), source, repaired, Targets(beyond), null, token); }
            catch (SyncException e) when (e.Message == TrimPlan.WrongParent) { refused = true; }
            pass &= refused;
            Console.WriteLine($"  end {beyond[beyond.Length - 1].EndMs} ms (2 frames past the tolerance) refused {Status(refused)}");
        }
        Console.WriteLine(pass ? "CROSS PASS" : "CROSS FAIL");
        return pass ? 0 : 1;

        static TrimTarget[] Targets(TrimRange[] keep) => keep.Select(range => new TrimTarget(range.StartMs, range.EndMs)).ToArray();

        async Task<bool> RepairCheck(string name, TrimRange[] stored, string repairer, string path, TrimVideo video,
            CancellationToken ct)
        {
            var plan = await TrimPlan.Snap((args, c) => ProcessAsync(repairer, args, c), path, video, Targets(stored), null, ct);
            var key = TrimRanges.Key("parent", stored);
            var keyOk = TrimRanges.Same(stored, plan.Keep) && key == TrimRanges.Key("parent", plan.Keep);
            var inner = true;
            for (var i = 0; i < stored.Length; i++)
            {
                inner &= Math.Abs(plan.Frames[i].Start - stored[i].StartMs) <= 1;
                if (i < stored.Length - 1) inner &= Math.Abs(plan.Frames[i].End - stored[i].EndMs) <= 1;
            }
            var storedEnd = stored[stored.Length - 1].EndMs;
            var renderedEnd = plan.Frames[stored.Length - 1].End;
            var toEnd = Math.Abs(storedEnd - video.EndMs) <= video.FrameMs + 1;
            var endOk = toEnd ? Math.Abs(renderedEnd - video.EndMs) < 0.001 : Math.Abs(renderedEnd - storedEnd) <= 1;
            var ok = keyOk && inner && endOk;
            Console.WriteLine($"  {name}: stored {stored.ToCanonicalString()}; ranges and key unchanged {Status(keyOk)}; " +
                $"other boundaries exact {Status(inner)}; stored end {storedEnd} ms renders to {renderedEnd:F3} ms " +
                $"({(toEnd ? "this binary's videoEnd " + video.EndMs.ToString("F3", CultureInfo.InvariantCulture) : "exact")}) {Status(endOk)}");
            return ok;
        }
    }

    private static async Task<bool> FrameIdentity(string ffmpeg, string source, string filtered, TrimVideo video,
        TrimRenderPlan plan, int index, CancellationToken token)
    {
        var first = (int)Math.Round((plan.Frames[index].Start - video.FirstMs) / video.FrameMs);
        var count = plan.FrameCounts[index];
        var actual = plan.FrameCounts.Take(index).Sum();
        async Task<string[]> Hash(string file, int start)
        {
            var args = $"-v error -i {TrimPlan.Quote(file)} -map 0:v:0 -vf \"select=eq(n\\,{start})+eq(n\\,{start + count - 1})\" " +
                "-frames:v 2 -fps_mode passthrough -f framemd5 -";
            return (await ProcessAsync(ffmpeg, args, token)).Split('\n').Where(line => line.StartsWith("0,"))
                .Select(line => line.Split(',').Last().Trim()).ToArray();
        }
        var a = await Hash(source, first);
        var b = await Hash(filtered, actual);
        var ok = a.Length == 2 && a.SequenceEqual(b);
        Console.WriteLine($"Piece {index + 1} first/last framemd5 {Status(ok)}");
        return ok;
    }

    public static async Task<int> EdgesAsync(string ffmpeg, string folder, CancellationToken token)
    {
        folder = OutputPath(folder);
        Directory.CreateDirectory(folder);
        string FileAt(string name) => Path.Combine(folder, name);
        TrimPlan.Run run = (args, ct) => ProcessAsync(ffmpeg, args, ct);
        async Task Generate(string name, string args) => await run("-v error -y " + args + " " + TrimPlan.Quote(FileAt(name)), token);
        const string source = "-f lavfi -i testsrc2=size=128x72:rate=25:duration=25";
        const string sound = "-f lavfi -i sine=frequency=440:sample_rate=44100:duration=25";
        await Generate("source.mp4", $"{source} {sound} -c:v libx264 -c:a aac");
        await Generate("silent.mp4", $"{source} -c:v libx264");
        await Generate("audio.m4a", $"{sound} -c:a aac");
        await Generate("delay-a.mp4", $"{source} -itsoffset 0.5 -i {TrimPlan.Quote(FileAt("audio.m4a"))} -c:v libx264 -c:a copy");
        await Generate("delay-v.mp4", $"{sound} -itsoffset 0.5 {source} -map 1:v -map 0:a -fps_mode passthrough -c:v libx264 -c:a aac");
        await Generate("vfr.mp4", $"{source} -vf \"setpts=PTS+floor(N/3)*0.04/TB\" -fps_mode vfr -c:v libx264");

        await Generate("fragmented-cfr.mp4", $"{source} -c:v libx264 -movflags +frag_keyframe+empty_moov");
        await Generate("vfr-middle.mp4", $"{source} -vf \"select=not(eq(n\\,250))\" -fps_mode vfr -c:v libx264");
        var pass = true;
        foreach (var name in new[] { "delay-a.mp4", "delay-v.mp4", "vfr.mp4", "vfr-middle.mp4" })
        {
            var refused = false;
            try { await TrimPlan.Probe(run, FileAt(name), token); }
            catch (SyncException e) when (e.Message == TrimPlan.Unsupported) { refused = true; }
            pass &= refused;
            Console.WriteLine($"{name} refused {Status(refused)}");
        }
        // This fixture has an empty stts table, so scope is checked from the full decoded clock.
        var fragmented = await TrimPlan.Probe(run, FileAt("fragmented-cfr.mp4"), token);
        var fragmentOk = Math.Abs(fragmented.EndMs - 25000) < 1;
        pass &= fragmentOk;
        Console.WriteLine($"Fragmented CFR decoded-clock check {Status(fragmentOk)}");
        foreach (var name in new[] { "source.mp4", "silent.mp4" })
        {
            var path = FileAt(name);
            var video = await TrimPlan.Probe(run, path, token);
            var touching = new[] { new TrimTarget(0, 10000), new TrimTarget(10000, video.EndMs) };
            var plan = await TrimPlan.Snap(run, path, video, touching, null, token);
            pass &= await Render(ffmpeg, path, FileAt("render-" + name), video, plan, "libx264", token);
            var pieces = new[] { new TrimPiece(0, 0), new TrimPiece(10030, 9989) };
            var error = TrimPlan.ToTargets(pieces, 14500, video.FirstMs, video.EndMs, 1, out var targets);
            if (error != null) throw new SyncException(error);
            plan = await TrimPlan.Snap(run, path, video, targets, pieces, token);
            pass &= RoundTrip(pieces, targets, plan, video, 1);

            var shortPiece = new[] { new TrimTarget(0, 10000), new TrimTarget(22000, video.EndMs) };
            var exact = await TrimPlan.Snap(run, path, video, shortPiece, null, token);
            var lossless = FileAt(Path.GetFileNameWithoutExtension(name) + "-short.mkv");
            await run(TrimPlan.Command(path, lossless, video, exact, "libx264", lossless: true), token);
            Console.WriteLine($"{name}, 3 s last piece");
            pass &= await FrameIdentity(ffmpeg, path, lossless, video, exact, 1, token);
        }

        // Codex's case at 59.94 fps: summing whole-ms stored lengths used to drift the last offset past the bound.
        await Generate("ntsc.mp4", "-f lavfi -i testsrc2=size=128x72:rate=60000/1001:duration=40 -c:v libx264");
        var ntsc = FileAt("ntsc.mp4");
        var ntscVideo = await TrimPlan.Probe(run, ntsc, token);
        var ntscPieces = new[]
        {
            new TrimPiece(0, 11400), new TrimPiece(4146, 11420), new TrimPiece(7814, 11800),
            new TrimPiece(11661, 11840), new TrimPiece(16102, 12160)
        };
        var ntscError = TrimPlan.ToTargets(ntscPieces, 20000, ntscVideo.FirstMs, ntscVideo.EndMs, 1, out var ntscTargets);
        if (ntscError != null) throw new SyncException(ntscError);
        var ntscPlan = await TrimPlan.Snap(run, ntsc, ntscVideo, ntscTargets, ntscPieces, token);
        Console.WriteLine($"59.94 fps round trip (frame {ntscVideo.FrameMs:F4} ms)");
        pass &= RoundTrip(ntscPieces, ntscTargets, ntscPlan, ntscVideo, 1);

        var shortAudio = FileAt("short-audio.mp4");
        await Generate("short-audio.mp4", $"{source} {sound} -af atrim=duration=5 -c:v libx264 -c:a aac");
        var shortAudioVideo = await TrimPlan.Probe(run, shortAudio, token);
        var shortAudioPlan = await TrimPlan.Snap(run, shortAudio, shortAudioVideo,
            new[] { new TrimTarget(0, 5000), new TrimTarget(15000, 20000) }, null, token);
        var shortAudioOutput = FileAt("render-short-audio.mp4");
        pass &= await Render(ffmpeg, shortAudio, shortAudioOutput, shortAudioVideo, shortAudioPlan, "libx264", token);
        var silence = await run($"-hide_banner -ss 5.5 -i {TrimPlan.Quote(shortAudioOutput)} -t 4 " +
            "-vn -af silencedetect=noise=-60dB:d=3 -f null -", token);
        var silenceOk = silence.Contains("silence_start:") && silence.Contains("silence_end:");
        Console.WriteLine($"Piece without input audio padded with silence {Status(silenceOk)}");
        pass &= silenceOk;

        foreach (var rate in new[] { 44100, 48000 })
            pass &= await ClickTrack(ffmpeg, folder, rate, token);
        Console.WriteLine(pass ? "EDGES PASS" : "EDGES FAIL");
        return pass ? 0 : 1;
    }

    // §8.2: a 5 ms beep every second, cut into 3 pieces off the AAC frame grid. Every beep at least 50 ms inside a kept
    // range must come out within 1 ms of where the snapped ranges put it.
    private static async Task<bool> ClickTrack(string ffmpeg, string folder, int rate, CancellationToken token)
    {
        TrimPlan.Run run = (args, ct) => ProcessAsync(ffmpeg, args, ct);
        var source = Path.Combine(folder, $"click-{rate}.mp4");
        await run("-v error -y -f lavfi -i testsrc2=size=128x72:rate=24:duration=40 -f lavfi -i " +
            $"\"aevalsrc='if(lt(mod(t,1),0.005),sin(2*PI*1000*t),0)':s={rate}:d=40\" -c:v libx264 -c:a aac " +
            TrimPlan.Quote(source), token);
        var video = await TrimPlan.Probe(run, source, token);
        long Snapped(double ms) => (long)Math.Round(Math.Round(ms / video.FrameMs) * video.FrameMs);
        var stored = new[]
        {
            new TrimTarget(0, Snapped(10370)), new TrimTarget(Snapped(15110), Snapped(24530)),
            new TrimTarget(Snapped(30070), Math.Round(video.EndMs))
        };
        var plan = await TrimPlan.Snap(run, source, video, stored, null, token);
        var output = Path.Combine(folder, $"click-{rate}-render.mp4");
        Console.WriteLine($"Click track {rate} Hz: keep {plan.Keep.ToCanonicalString()}");
        var pass = await Render(ffmpeg, source, output, video, plan, "libx264", token);

        var input = await DecodePcm(ffmpeg, source, 41, output + ".source.f32", token);
        var rendered = await DecodePcm(ffmpeg, output, 41, output + ".render.f32", token);
        var worst = 0.0;
        var count = 0;
        var missing = 0;
        var elapsed = 0.0;
        var errors = new List<string>();
        for (var piece = 0; piece < plan.Frames.Count; piece++)
        {
            var range = plan.Frames[piece];
            for (var beep = (int)Math.Ceiling(range.Start / 1000); beep * 1000.0 < range.End; beep++)
            {
                var onset = Onset(input, beep * 1000.0, rate);
                if (onset is not { } sourceMs || sourceMs < range.Start + 50 || sourceMs > range.End - 50) continue;
                var expected = elapsed + sourceMs - range.Start;
                var actual = Onset(rendered, expected, rate);
                var error = actual is { } outMs ? outMs - expected : double.NaN;
                count++;
                if (double.IsNaN(error)) missing++;
                else if (Math.Abs(error) > Math.Abs(worst)) worst = error;
                errors.Add($"{beep}s:{error:+0.00;-0.00}");
            }
            elapsed += range.End - range.Start;
        }
        var ok = count > 0 && missing == 0 && Math.Abs(worst) <= 1;
        Console.WriteLine($"Click track {rate} Hz: {count} beeps ({missing} not found in the render), worst onset error " +
            $"{worst:+0.000;-0.000} ms {Status(ok)}");
        Console.WriteLine("  errors (ms): " + string.Join(" ", errors));
        return pass && ok;
    }

    // The first sample at or above half the beep's peak, within ±20 ms of the expected time.
    private static double? Onset(float[] samples, double expectedMs, int rate)
    {
        var from = Math.Max(0, (int)Math.Floor((expectedMs - 20) * rate / 1000));
        var to = Math.Min(samples.Length - 1, (int)Math.Ceiling((expectedMs + 20) * rate / 1000));
        var peak = 0f;
        for (var i = from; i <= to; i++) peak = Math.Max(peak, Math.Abs(samples[i]));
        if (peak < 0.05f) return null;
        for (var i = from; i <= to; i++)
            if (Math.Abs(samples[i]) >= peak / 2) return i * 1000.0 / rate;
        return null;
    }

    private static string Status(bool pass) => pass ? "PASS" : "FAIL";

    private static string OutputPath(string path)
    {
        var root = Path.GetFullPath(".tmp-trim") + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(path);
        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Trim harness outputs must be inside .tmp-trim.");
        return full;
    }
}
