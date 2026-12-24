using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace BeatSaberTheater.Sync.Trim;

internal readonly struct TrimPiece
{
    public TrimPiece(double songStartMs, double offsetMs) { SongStartMs = songStartMs; OffsetMs = offsetMs; }
    public double SongStartMs { get; }
    public double OffsetMs { get; }
}

internal readonly struct TrimTarget
{
    public TrimTarget(double start, double end) { Start = start; End = end; }
    public double Start { get; }
    public double End { get; }
}

internal sealed class TrimVideo
{
    public double ContainerStartMs;
    public double FirstMs;
    public double EndMs;
    public double FrameMs;
    public string FrameTimeBase = "";
    public string FrameRate = "";
    public double TickMs;
    public int Bitrate;
    public int SampleRate;
}

internal sealed class TrimRenderPlan
{
    public TrimRenderPlan(TrimRange[] keep, TrimTarget[] frames, TrimVideo video)
    {
        Keep = keep;
        Frames = frames;
        FrameCounts = frames.Select(f => (int)Math.Round((f.End - f.Start) / video.FrameMs)).ToArray();
    }

    public IReadOnlyList<TrimRange> Keep { get; }
    public IReadOnlyList<TrimTarget> Frames { get; }
    public IReadOnlyList<int> FrameCounts { get; }
    public double DurationMs => Frames.Sum(f => f.End - f.Start);
}

internal static class TrimPlan
{
    public const string Unsupported = "Trimming isn't supported for this video yet (variable frame rate or delayed streams).";
    public const string WrongParent = "The downloaded video differs from the one this trim was made from. Open Trim to make a new one.";
    public const string Backward = "This cut would jump backwards in the video.";
    public const string WrongLength = "The trimmed video came out the wrong length.";

    public static string? ToTargets(IReadOnlyList<TrimPiece> pieces, double songMs, double firstMs, double endMs,
        double speed, out TrimTarget[] ranges)
    {
        ranges = new TrimTarget[pieces.Count];
        if (pieces.Count == 0 || pieces.Count > TrimRanges.MaxPieces || pieces[0].SongStartMs != 0 ||
            !(speed > 0) || double.IsInfinity(speed))
            return "This trim plan is invalid.";
        for (var i = 0; i < pieces.Count; i++)
        {
            var piece = pieces[i];
            var end = i + 1 == pieces.Count ? songMs : pieces[i + 1].SongStartMs;
            if (!(end > piece.SongStartMs)) return "A cut lies outside the song.";
            var startVideo = piece.SongStartMs * speed + piece.OffsetMs;
            var endVideo = end * speed + piece.OffsetMs;
            if (!(startVideo < endMs && endVideo > firstMs)) return "A piece lies outside the video.";
            var start = Math.Max(firstMs, startVideo - (i == 0 ? 5000 : 0));
            var finish = Math.Min(endMs, endVideo + (i + 1 == pieces.Count ? 5000 : 0));
            if (i > 0 && start < ranges[i - 1].End) return Backward;
            if (finish - start < 1000) return "Each kept part must be at least one second long.";
            ranges[i] = new TrimTarget(start, finish);
        }
        return null;
    }

    // With frameMs > 0, each earlier piece adds its length snapped to the frame grid: the output is CFR at the
    // source's rate, so every join is on that grid, and the stored ranges' ms rounding doesn't accumulate.
    public static TrimPiece[] FromKeep(IReadOnlyList<TrimRange> keep, double offsetMs, double speed, double frameMs = 0)
    {
        var pieces = new TrimPiece[keep.Count];
        pieces[0] = new TrimPiece(0, offsetMs);
        var elapsed = 0.0;
        for (var i = 1; i < keep.Count; i++)
        {
            double length = keep[i - 1].EndMs - keep[i - 1].StartMs;
            elapsed += frameMs > 0 ? Math.Round(length / frameMs) * frameMs : length;
            var cut = (elapsed - (offsetMs - keep[0].StartMs)) / speed;
            pieces[i] = new TrimPiece(cut, keep[i].StartMs - cut * speed);
        }
        return pieces;
    }

    // The caller supplies its own process lifetime management. Probing and rendering share argument generation.
    internal delegate Task<string> Run(string args, CancellationToken token);

    // Optional, for passes with one stderr line per frame: hands each line over instead of buffering the whole log.
    internal delegate Task RunLines(string args, Action<string> stderrLine, CancellationToken token);

    private static readonly Regex Frame = new(@"Parsed_showinfo[^\r\n]*?\bn:\s*\d+\s+pts:\s*(-?\d+)");
    private static readonly Regex TimeBase = new(@"config in time_base:\s*(\d+)/(\d+), frame_rate:\s*(\d+)/(\d+)");
    private static string VideoProbe(string input, string limit) =>
        $"-hide_banner -nostdin -copyts {input} -map 0:v:0 -an -vf showinfo=checksum=0 {limit} -fps_mode passthrough -f null -";

    public static async Task<TrimVideo> Probe(Run run, string path, CancellationToken token, RunLines? runLines = null)
    {
        var input = "-i " + Quote(path);
        var head = await run(VideoProbe(input, "-frames:v 8"), token).ConfigureAwait(false);
        var stream = Regex.Match(head, @"(?m)^\s*Stream #.*?Video:.*$").Value;
        if (!stream.Contains("Video: h264")) throw new SyncException("Trim needs an H.264 MP4 library video.");
        var basis = TimeBase.Match(head);
        if (!basis.Success || Number(basis.Groups[3].Value) <= 0 || Number(basis.Groups[4].Value) <= 0)
            throw new SyncException(Unsupported);
        var video = new TrimVideo
        {
            TickMs = 1000 * Number(basis.Groups[1].Value) / Number(basis.Groups[2].Value),
            FrameTimeBase = basis.Groups[4].Value + "/" + basis.Groups[3].Value,
            FrameRate = basis.Groups[3].Value + "/" + basis.Groups[4].Value,
            FrameMs = 1000 * Number(basis.Groups[4].Value) / Number(basis.Groups[3].Value),
            ContainerStartMs = 1000 * Capture(head, @"Duration:.*?start:\s*(-?[\d.]+)"),
            Bitrate = (int)(1000 * Capture(stream, @"([\d.]+) kb/s")),
            SampleRate = (int)Capture(head, @"(?m)^\s*Stream #[^\r\n]*?Audio:[^\r\n]*?(\d+) Hz")
        };
        var fps = Capture(stream, @"([\d.]+) fps");
        var tbr = Capture(stream, @"([\d.]+) tbr");
        if (fps <= 0 || tbr <= 0 || Math.Abs(fps - tbr) > 0.00001)
            throw new SyncException(Unsupported);
        var timing = MatchesSampleTiming(path, (uint)Number(basis.Groups[3].Value),
            (uint)Number(basis.Groups[4].Value), token);
        if (timing == false) throw new SyncException(Unsupported);
        var first = FrameTimes(head, video, opening: true);
        if (first.Length == 0 || Math.Abs(first[0]) > 1) throw new SyncException(Unsupported);
        video.FirstMs = first[0];
        if (timing == null)
        {
            // An empty sample table (fragmented MP4) can't rule out cadence changes between
            // windows. Check its full decoded timestamp sequence before offering the editor.
            var frames = runLines == null
                ? FrameTimes(await run(VideoProbe(input, ""), token).ConfigureAwait(false), video)
                : FrameTimes(await FramePtsByLine(runLines, VideoProbe(input, ""), null, token).ConfigureAwait(false), video);
            if (frames.Length == 0) throw new SyncException(Unsupported);
        }
        if (video.SampleRate > 0)
        {
            var audio = await run($"-hide_banner -nostdin -copyts {input} -map 0:a:0 -vn -af ashowinfo -frames:a 1 -f null -",
                token).ConfigureAwait(false);
            var pts = Regex.Match(audio, @"Parsed_ashowinfo[^\r\n]*?\bpts:\s*(-?\d+)");
            if (!pts.Success ||
                Math.Abs(1000 * Number(pts.Groups[1].Value) / video.SampleRate - video.ContainerStartMs) > 1)
                throw new SyncException(Unsupported);
        }

        foreach (var tail in new[] { 3, 10, 30 })
        {
            var frames = FrameTimes(await run(VideoProbe($"-sseof -{tail} {input}", ""), token)
                .ConfigureAwait(false), video);
            if (frames.Length == 0) continue;
            video.EndMs = frames[frames.Length - 1] + video.FrameMs;
            return video;
        }
        throw new SyncException("Could not read the last frame of the video.");
    }

    // ffmpeg's input banner rounds the rate to two decimals. Check the MP4 sample table against the
    // exact decoded-rate rational as well, so a small cadence change outside the decoded windows isn't hidden.
    // Return null for fragmented MP4s so the caller can verify the full decoded clock.
    private static bool? MatchesSampleTiming(string path, uint numerator, uint denominator, CancellationToken token)
    {
        using var file = File.OpenRead(path);
        using var reader = new BinaryReader(file);
        var movie = Child(0, file.Length, 0x6d6f6f76); // moov
        if (movie == null) return null;
        foreach (var track in Children(movie.Value.Start, movie.Value.End))
        {
            if (track.Kind != 0x7472616b) continue; // trak
            var media = Child(track.Start, track.End, 0x6d646961); // mdia
            if (media == null) continue;
            var handler = Child(media.Value.Start, media.Value.End, 0x68646c72); // hdlr
            if (handler == null || handler.Value.End - handler.Value.Start < 12) continue;
            file.Position = handler.Value.Start + 8;
            if (U32() != 0x76696465) continue; // vide

            var header = Child(media.Value.Start, media.Value.End, 0x6d646864); // mdhd
            var info = Child(media.Value.Start, media.Value.End, 0x6d696e66); // minf
            if (header == null || info == null) return false;
            file.Position = header.Value.Start;
            var version = reader.ReadByte();
            var scalePosition = header.Value.Start + (version == 1 ? 20 : 12);
            if (scalePosition + 4 > header.Value.End) return false;
            file.Position = scalePosition;
            var timescale = U32();

            var table = Child(info.Value.Start, info.Value.End, 0x7374626c); // stbl
            if (table == null) return false;
            var time = Child(table.Value.Start, table.Value.End, 0x73747473); // stts
            if (time == null || time.Value.End - time.Value.Start < 8) return false;
            file.Position = time.Value.Start + 4; // Skip version and flags.
            var entries = U32();
            if (entries > (time.Value.End - file.Position) / 8) return false;
            long samples = 0;
            uint frameTicks = 0;
            for (var i = 0U; i < entries; i++)
            {
                token.ThrowIfCancellationRequested();
                var count = U32();
                frameTicks = U32();
                if (count == 0 || frameTicks == 0 || (ulong)frameTicks * numerator != (ulong)timescale * denominator)
                    return false;
                samples += count;
            }

            var composition = Child(table.Value.Start, table.Value.End, 0x63747473); // ctts
            if (samples == 0) return null;
            if (composition == null) return true;
            if (composition.Value.End - composition.Value.Start < 8) return false;
            file.Position = composition.Value.Start;
            var signedOffsets = reader.ReadByte() == 1;
            file.Position = composition.Value.Start + 4;
            var runs = U32();
            if (runs == 0 || runs > (composition.Value.End - file.Position) / 8) return false;
            // B frames reorder PTS without changing cadence. Sort composition runs on the presentation
            // grid and reject holes or duplicates, even if they occur outside the decoded windows.
            var presentation = new List<(long Start, long End)>();
            long sample = 0;
            long origin = 0;
            for (var i = 0U; i < runs; i++)
            {
                token.ThrowIfCancellationRequested();
                var count = U32();
                var raw = U32();
                var offset = signedOffsets ? (long)unchecked((int)raw) : raw;
                if (i == 0) origin = offset;
                var delta = offset - origin;
                if (count == 0 || delta % frameTicks != 0 || sample + count > samples) return false;
                var start = sample + delta / frameTicks;
                presentation.Add((start, start + count));
                sample += count;
            }
            presentation.Sort((a, b) => a.Start.CompareTo(b.Start));
            return sample == samples && presentation.Zip(presentation.Skip(1), (a, b) => a.End == b.Start)
                .All(touch => touch);
        }
        return null;

        uint U32() => (uint)reader.ReadByte() << 24 | (uint)reader.ReadByte() << 16 |
            (uint)reader.ReadByte() << 8 | reader.ReadByte();

        (uint Kind, long Start, long End)? Child(long start, long end, uint kind)
        {
            foreach (var box in Children(start, end))
                if (box.Kind == kind) return box;
            return null;
        }

        IEnumerable<(uint Kind, long Start, long End)> Children(long start, long end)
        {
            while (end - start >= 8)
            {
                token.ThrowIfCancellationRequested();
                file.Position = start;
                var length = (ulong)U32();
                var kind = U32();
                if (length == 1)
                {
                    if (end - start < 16) yield break;
                    length = (ulong)U32() << 32 | U32();
                }
                else if (length == 0) length = (ulong)(end - start);
                if (length < (ulong)(file.Position - start) || length > (ulong)(end - start)) yield break;
                var next = start + (long)length;
                yield return (kind, file.Position, next);
                start = next;
            }
        }
    }

    // The integer PTS of each showinfo frame line. The string and line paths share this parsing.
    private static List<double> FramePts(string log) =>
        Frame.Matches(log).Cast<Match>().Select(match => Number(match.Groups[1].Value)).ToList();

    private static void AddFramePts(string line, List<double> pts)
    {
        var match = Frame.Match(line);
        if (match.Success) pts.Add(Number(match.Groups[1].Value));
    }

    // timeBase receives the first time-base match, which comes before the frame lines.
    private static async Task<List<double>> FramePtsByLine(RunLines runLines, string args, Action<Match>? timeBase,
        CancellationToken token)
    {
        var pts = new List<double>();
        var basisFound = timeBase == null;
        await runLines(args, line =>
        {
            if (!basisFound)
            {
                var basis = TimeBase.Match(line);
                if (basis.Success)
                {
                    basisFound = true;
                    timeBase!(basis);
                }
            }
            AddFramePts(line, pts);
        }, token).ConfigureAwait(false);
        return pts;
    }

    private static double[] FrameTimes(string log, TrimVideo video, bool opening = false) =>
        FrameTimes(FramePts(log), video, opening);

    private static double[] FrameTimes(List<double> pts, TrimVideo video, bool opening = false)
    {
        // pts_time is printed with only six significant digits. Parse integer PTS in the decoded filter timebase.
        var frames = pts.Select(value => value * video.TickMs - video.ContainerStartMs).ToArray();
        if (frames.Length == 0) return frames;
        var origin = opening ? frames[0] : video.FirstMs;
        for (var i = 0; i < frames.Length; i++)
        {
            var expected = origin + Math.Round((frames[i] - origin) / video.FrameMs) * video.FrameMs;
            if (Math.Abs(frames[i] - expected) > video.TickMs * 0.51 + 0.001 ||
                (i > 0 && Math.Abs(frames[i] - frames[i - 1] - video.FrameMs) > video.TickMs * 1.01 + 0.001))
                throw new SyncException(Unsupported);
        }
        return frames;
    }

    private static async Task<double[]> Window(Run run, string path, TrimVideo video, double time,
        CancellationToken token)
    {
        var seek = Math.Max(0, time - 2000);
        var log = await run(VideoProbe($"-ss {Seconds(seek)} -i {Quote(path)}", $"-t {Seconds(Math.Max(4000, time + 2000 + video.ContainerStartMs))}"),
            token).ConfigureAwait(false);
        return FrameTimes(log, video).Where(f => Math.Abs(f - time) <= 2000 + video.FrameMs).ToArray();
    }

    private static double Choose(IReadOnlyList<double> times, double target, bool repair)
    {
        if (times.Count == 0) throw new SyncException(WrongParent);
        var best = times.OrderBy(time => Math.Abs(time - target)).First();
        var rounded = repair ? target : Math.Max(0, Math.Round(best));
        if (times.Count(time => Math.Abs(time - rounded) <= 1.000001) != 1)
            throw new SyncException(WrongParent);
        return best;
    }

    public static async Task<TrimRenderPlan> Snap(Run run, string path, TrimVideo video,
        IReadOnlyList<TrimTarget> targets, IReadOnlyList<TrimPiece>? pieces, CancellationToken token)
    {
        var repair = pieces == null;
        var starts = new double[targets.Count];
        for (var i = 0; i < targets.Count; i++)
            starts[i] = Choose(await Window(run, path, video, targets[i].Start, token).ConfigureAwait(false),
                targets[i].Start, repair);
        var fileOffset = repair ? 0 : pieces![0].OffsetMs - starts[0];
        var elapsed = 0.0;
        var exact = new TrimTarget[targets.Count];
        var keep = new TrimRange[targets.Count];
        long storedElapsed = 0;
        for (var i = 0; i < targets.Count; i++)
        {
            var next = i + 1;
            var aim = repair || next == targets.Count ? targets[i].End :
                starts[i] + starts[next] + fileOffset - pieces![next].OffsetMs - elapsed;
            List<double> window;
            double end;
            if (repair && next == targets.Count && Math.Abs(aim - video.EndMs) <= video.FrameMs + 1 &&
                video.EndMs > starts[i])
            {
                // ffmpeg builds may disagree on the last frame. A stored end at the video's end renders to this
                // binary's end; the stored ranges, and so the key, stay as they are.
                window = new List<double>();
                end = video.EndMs;
            }
            else
            {
                window = (await Window(run, path, video, aim, token).ConfigureAwait(false)).ToList();
                if (Math.Abs(video.EndMs - aim) <= 2000 + video.FrameMs) window.Add(video.EndMs);
                end = Choose(window.Where(time => time > starts[i] && time <= video.EndMs + 0.001 &&
                    (next == targets.Count || time <= starts[next])).ToArray(), aim, repair);
            }
            if (!repair && Math.Abs(end - aim) > video.FrameMs / 2 + 0.001 && next != targets.Count)
                throw new SyncException("The cut can't be aligned to video frames.");
            exact[i] = new TrimTarget(starts[i], end);
            var startMs = repair ? (long)targets[i].Start : Math.Max(0, (long)Math.Round(starts[i]));
            var endMs = repair ? (long)targets[i].End : (long)Math.Round(end);
            elapsed += end - starts[i];
            if (!repair && next < targets.Count)
            {
                // Prefer the integer end that keeps the cumulative stored duration closest to the exact
                // clock. It still has to identify the same unique decoded boundary when rendering again.
                var jointEnd = startMs + (long)Math.Round(elapsed) - storedElapsed;
                if (jointEnd - startMs >= 1000 &&
                    jointEnd <= Math.Max(0, Math.Round(starts[next])) &&
                    Math.Abs(jointEnd - end) <= 1 && window.Count(t => Math.Abs(jointEnd - t) <= 1) == 1)
                    endMs = jointEnd;
            }
            keep[i] = new TrimRange(startMs, endMs);
            storedElapsed += endMs - startMs;
        }
        if (!TrimRanges.Validate(keep)) throw new SyncException(repair ? WrongParent :
            "Snapping left an overlapping part or a part shorter than one second.");
        return new TrimRenderPlan(keep, exact, video);
    }

    public static string Command(string path, string output, TrimVideo video, TrimRenderPlan plan,
        string encoder, bool lossless = false)
    {
        var audio = video.SampleRate > 0;
        // Each part opens its own decoder. Many GPU decoders could run out of video memory next to the game.
        var decoder = lossless || plan.Frames.Count > 8 ? "" : encoder;
        var decode = decoder switch
        {
            "h264_nvenc" => "-hwaccel cuda",
            "h264_amf" => "-hwaccel d3d11va -hwaccel_device amd",
            "h264_qsv" => "-hwaccel d3d11va",
            _ => "-threads 2"
        };
        // ffmpeg hands the decoder's D3D11 device to the AMF encoder, and the default adapter of an NVIDIA + AMD laptop
        // is the NVIDIA card, where AMF fails. So name the AMD adapter by its vendor.
        var device = decoder == "h264_amf" ? "-init_hw_device d3d11va=amd:,vendor_id=0x1002 " : "";
        var inputs = plan.Frames.Select(frame =>
            $"-ss {Seconds(Math.Max(0, frame.Start - 1000))} {decode} -i {Quote(path)}").ToList();
        var filters = new List<string>();
        var segments = "";
        for (var i = 0; i < plan.Frames.Count; i++)
        {
            var frame = plan.Frames[i];
            var start = frame.Start + video.ContainerStartMs;
            var end = frame.End + video.ContainerStartMs;
            var startPts = (long)Math.Round(start / video.TickMs);
            var endPts = (long)Math.Round(end / video.TickMs);
            filters.Add($"[{i}:v:0]trim=start_pts={startPts}:end_pts={endPts},setpts=PTS-{startPts}[v{i}]");
            segments += $"[v{i}]";
            if (!audio) continue;
            var samples = (long)Math.Round((frame.End - frame.Start) * video.SampleRate / 1000);
            var audioStart = Math.Round(start * video.SampleRate / 1000);
            var audioEnd = audioStart + samples;
            // A finite silent stream keeps even an entirely empty atrim at exactly the planned length.
            filters.Add($"[{i}:a:0]atrim=start_pts={audioStart}:end_pts={audioEnd},asetpts=PTS-{audioStart}," +
                $"aresample=async=1:first_pts=0,apad=whole_len={samples},atrim=end_sample={samples}[sound{i}]");
            filters.Add($"anullsrc=r={video.SampleRate}:cl=stereo,atrim=end_sample={samples}[silence{i}]");
            filters.Add($"[sound{i}]aformat=channel_layouts=stereo[stereo{i}]");
            filters.Add($"[silence{i}][stereo{i}]amix=inputs=2:duration=first:dropout_transition=0,volume=2[a{i}]");
            segments += $"[a{i}]";
        }

        // AAC sample rounding and concat's microsecond clock must not move a video join off its CFR frame.
        filters.Add($"{segments}concat=n={plan.Frames.Count}:v=1:a={(audio ? "1[joined][a]" : "0[joined]")}");
        filters.Add($"[joined]settb=expr={video.FrameTimeBase},setpts=N[v]");
        var codecs = lossless ? "-c:v ffv1" : EncoderArgs(encoder, video.Bitrate);
        var audioArgs = audio ? "-map \"[a]\" -c:a aac -b:a 128k " : "";
        var faststart = lossless ? "" : "-movflags +faststart ";
        return $"-hide_banner -nostdin -copyts {device}{string.Join(" ", inputs)} -filter_complex_threads 1 " +
            $"-filter_complex {Quote(string.Join(";", filters))} -map \"[v]\" {audioArgs}" +
            $"-fps_mode cfr -r {video.FrameRate} -enc_time_base {video.FrameTimeBase} {codecs} {faststart}-progress pipe:1 -nostats -y {Quote(output)}";
    }

    public static readonly string[] Encoders = { "h264_nvenc", "h264_amf", "h264_qsv", "libx264" };

    public static string EncoderPreset(string name) => name switch
    {
        "h264_nvenc" => "-preset p4",
        "h264_amf" => "-quality speed",
        "h264_qsv" => "-preset veryfast",
        _ => "-preset veryfast"
    };

    private static string EncoderArgs(string name, int bitrate)
    {
        // YouTube's busiest seconds reach about 5x their own average bitrate, and a lower cap makes them blocky.
        var cap = bitrate > 0 ? 4L * bitrate : 20000000L;
        var buffer = 2 * cap;
        var settings = name switch
        {
            "h264_nvenc" => $"-rc vbr -cq 28 -b:v 0 -maxrate {cap} -bufsize {buffer} -pix_fmt yuv420p",
            "h264_amf" => "-rc cqp -qp_i 22 -qp_p 24 -pix_fmt yuv420p",
            "h264_qsv" => "-q:v 24 -pix_fmt nv12",
            _ => $"-crf 22 -maxrate {cap} -bufsize {buffer} -pix_fmt yuv420p"
        };
        return $"-c:v {name} {EncoderPreset(name)} {settings}";
    }

    public static string EncoderProbe(string name) =>
        $"-hide_banner -v error -nostdin -f lavfi -i testsrc2=size=1280x720:rate=30 -frames:v 1 {EncoderArgs(name, 0)} -f null -";

    public static async Task<(int Count, double DurationMs, double[] Joins)> Verify(Run run, string output,
        TrimRenderPlan plan, TrimVideo video, CancellationToken token, RunLines? runLines = null)
    {
        var args = VideoProbe("-i " + Quote(output), "");
        Match? basis;
        List<double> pts;
        if (runLines == null)
        {
            var log = await run(args, token).ConfigureAwait(false);
            basis = TimeBase.Match(log);
            pts = FramePts(log);
        }
        else
        {
            // About one line per frame: megabytes of text for a long video.
            basis = null;
            pts = await FramePtsByLine(runLines, args, match => basis = match, token).ConfigureAwait(false);
        }

        if (basis is not { Success: true }) return (0, 0, Array.Empty<double>());
        var outputTick = 1000 * Number(basis.Groups[1].Value) / Number(basis.Groups[2].Value);
        var frames = pts.Select(value => value * outputTick).ToArray();
        var count = 0;
        var joins = new List<double>();
        foreach (var length in plan.FrameCounts.Take(plan.FrameCounts.Count - 1))
        {
            count += length;
            joins.Add(count >= frames.Length ? double.NaN : frames[count] - frames[0]);
        }
        return (frames.Length, frames.Length == 0 ? 0 : frames[frames.Length - 1] - frames[0] + video.FrameMs,
            joins.ToArray());
    }

    internal static string Seconds(double value) => (value / 1000).ToString("0.000000000", CultureInfo.InvariantCulture);
    internal static string Quote(string value) => "\"" + Regex.Replace(value, "(\\\\*)\"", "$1$1\\\"") + "\"";
    private static double Number(string value) => double.Parse(value, CultureInfo.InvariantCulture);
    private static double Capture(string text, string pattern)
    {
        var match = Regex.Match(text, pattern);
        return match.Success ? Number(match.Groups[1].Value) : 0;
    }
}
