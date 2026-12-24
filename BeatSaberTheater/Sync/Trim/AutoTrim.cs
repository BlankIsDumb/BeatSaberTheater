using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace BeatSaberTheater.Sync.Trim;

internal sealed class AutoTrimResult
{
    public TrimPiece[]? Pieces;
    public List<(double SongMs, double Score, double PlateauMs)> Cuts = new();
    // Per cut: the cut search's bounds, and the counted stretch where both alignments match the song (or null).
    public List<(double LowMs, double HighMs)> SearchBounds = new();
    public List<(double StartMs, double EndMs)?> Shared = new();
    public List<(double OffsetMs, int Slices)> Alignments = new();
    // Plan 1 is Auto's own plan; the others move one cut to an end of its shared stretch. Empty without cuts.
    public List<TrimPlanOption> Plans = new();
    public SyncConfidence Confidence;
    public SyncResult Analysis = null!;
    public long TotalMs;
}

internal sealed class TrimPlanOption
{
    public TrimPlanOption(TrimPiece[] pieces, int changedCut, double score, string tag, double? sharedStartMs,
        double? sharedEndMs)
    {
        Pieces = pieces;
        ChangedCut = changedCut;
        Score = score;
        Tag = tag;
        SharedStartMs = sharedStartMs;
        SharedEndMs = sharedEndMs;
    }

    public TrimPiece[] Pieces { get; }
    // 1-based, like the editor's selected cut
    public int ChangedCut { get; }
    public double Score { get; }
    public string Tag { get; }
    public double? SharedStartMs { get; }
    public double? SharedEndMs { get; }
}

internal sealed class TrimAlignResult
{
    public bool Ok;
    public double SongStartMs;
    public double OffsetMs;
    public double JumpScore = double.NegativeInfinity;
    public double CutScore = double.NegativeInfinity;
    public string? Reason;
}

internal static class AutoTrim
{
    public const double AlignMinScore = 0.6;
    private const double SharedMinScore = 0.6;
    private const int MaxPlans = 3;

    private sealed class Alignment
    {
        public readonly List<SyncSlice> Slices = new();
        public double Latest => Slices[Slices.Count - 1].OffsetMs;
        public double Offset
        {
            get
            {
                var sorted = Slices.Select(s => s.OffsetMs).OrderBy(offset => offset).ToArray();
                return (sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) / 2;
            }
        }
    }

    public static Task<AutoTrimResult> AnalyzeAsync(string ffmpegPath, string songPath, string videoPath,
        float speed, CancellationToken token, bool useCache = false) => Task.Run(async () =>
    {
        var clock = Stopwatch.StartNew();
        var scoresBySlice = new Dictionary<SyncSlice, (float[] Scores, int Zero)>();
        var (analysis, song, video) = await SyncAnalyzer.AnalyzeEnvelopesAsync(ffmpegPath, songPath, videoPath, speed,
            token, (slice, scores, zero) => scoresBySlice.Add(slice, (scores, zero)), useCache).ConfigureAwait(false);
        var result = new AutoTrimResult { Analysis = analysis };
        var slices = analysis.Slices;
        var incumbent = new Alignment();
        var runs = new List<Alignment> { incumbent };
        var index = 0;
        while (index + 1 < slices.Count && !Sustained(slices[index], slices[index + 1])) index++;
        if (index + 1 >= slices.Count)
        {
            var peak = slices.Where(s => s.Valid && s.Score >= 0.5).OrderByDescending(s => s.Score)
                .ThenBy(s => Math.Abs(s.OffsetMs - analysis.OffsetMs)).FirstOrDefault();
            if (peak != null) incumbent.Slices.Add(peak);
            index = slices.Count;
        }
        else
        {
            incumbent.Slices.Add(slices[index++]);
            incumbent.Slices.Add(slices[index++]);
        }

        for (; index < slices.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            var slice = slices[index];
            if (!slice.Valid) continue;
            if (Math.Abs(slice.OffsetMs - incumbent.Latest) <= 30)
            {
                incumbent.Slices.Add(slice);
                continue;
            }

            // An ambiguous chorus can bridge a run. Its remote peak cannot move the median or either cut bracket.
            if (Supports(slice, incumbent.Latest, scoresBySlice, speed) || index + 1 >= slices.Count) continue;
            var next = slices[index + 1];
            if (!Sustained(slice, next) || Supports(next, incumbent.Latest, scoresBySlice, speed)) continue;
            var challenger = new Alignment();
            challenger.Slices.Add(slice);
            challenger.Slices.Add(next);
            var before = incumbent.Offset;
            var after = challenger.Offset;
            if (after <= before) continue;
            var cut = FindCut(song, video, incumbent.Slices.Last(), slice, before, after, speed, token);
            if (!cut.HasValue || cut.Value.SongMs - (result.Cuts.Count == 0 ? 0 : result.Cuts.Last().SongMs) < 1000 ||
                runs.Count >= TrimRanges.MaxPieces) continue;

            var trial = runs.Select((run, i) =>
                new TrimPiece(i == 0 ? 0 : result.Cuts[i - 1].SongMs, run.Offset))
                .Concat(new[] { new TrimPiece(cut.Value.SongMs, after) }).ToArray();
            if (TrimPlan.ToTargets(trial, analysis.SongSeconds * 1000, 0, analysis.VideoSeconds * 1000,
                speed, out _) != null) continue;
            result.Cuts.Add((cut.Value.SongMs, cut.Value.Score, cut.Value.PlateauMs));
            result.SearchBounds.Add((cut.Value.LowMs, cut.Value.HighMs));
            runs.Add(challenger);
            incumbent = challenger;
            index++;
        }

        if (incumbent.Slices.Count != 0)
        {
            result.Alignments.AddRange(runs.Select(run => (run.Offset, run.Slices.Count)));
            var pieces = runs.Select((run, i) =>
                new TrimPiece(i == 0 ? 0 : result.Cuts[i - 1].SongMs, Math.Round(run.Offset))).ToArray();
            result.Confidence = runs.All(run => run.Slices.Count >= 3 && run.Slices.Average(s => s.Score) >= 0.7) &&
                result.Cuts.All(cut => cut.Score >= 0.8) ? SyncConfidence.Strong : SyncConfidence.Unsure;
            if (TrimPlan.ToTargets(pieces, analysis.SongSeconds * 1000, 0, analysis.VideoSeconds * 1000,
                speed, out _) == null)
            {
                result.Pieces = pieces;
                AddPlans(result, song, video, speed, token);
            }
            else
            {
                result.Confidence = SyncConfidence.Unsure;
                result.Cuts.Clear();
                result.SearchBounds.Clear();
            }
        }
        else result.Confidence = SyncConfidence.None;
        result.TotalMs = clock.ElapsedMilliseconds;
        return result;
    }, token);

    // SURE or LIKELY for Auto's own plan. An alternative is LIKELY when it scores within 0.05 of Auto's split score at
    // the same cut, else UNSURE.
    public static string Tag(bool planOne, SyncConfidence confidence, double score, double planOneScore) =>
        planOne ? confidence == SyncConfidence.Strong ? "SURE" : "LIKELY"
            : score >= planOneScore - 0.05 ? "LIKELY" : "UNSURE";

    public static int MatchPercent(double score) =>
        double.IsNaN(score) ? 0 : (int)Math.Max(0, Math.Min(100, Math.Round(score * 100)));

    private static void AddPlans(AutoTrimResult result, float[] song, float[] video, float speed,
        CancellationToken token)
    {
        var pieces = result.Pieces!;
        if (result.Cuts.Count == 0) return;
        var songMs = result.Analysis.SongSeconds * 1000;
        var videoMs = result.Analysis.VideoSeconds * 1000;
        var alternatives = new List<TrimPlanOption>();
        var first = -1;
        for (var k = 0; k < result.Cuts.Count; k++)
        {
            token.ThrowIfCancellationRequested();
            var a = Lag(pieces[k].OffsetMs, speed);
            var b = Lag(pieces[k + 1].OffsetMs, speed);
            var cutMs = pieces[k + 1].SongStartMs;
            var previous = pieces[k].SongStartMs;
            var next = k + 2 < pieces.Length ? pieces[k + 2].SongStartMs : songMs;
            var (lowMs, highMs) = result.SearchBounds[k];
            var shared = SharedStretch(song, video, a, b, Math.Max(lowMs - 20000, previous + 1000),
                Math.Min(highMs + 20000, next - 1000), cutMs, token);
            result.Shared.Add(shared);
            if (shared is not { } span) continue;

            var kept = new List<double>();
            foreach (var position in new[] { span.StartMs, span.EndMs })
            {
                if (Math.Abs(position - cutMs) <= 1000 || kept.Any(other => Math.Abs(position - other) <= 1000)) continue;
                var score = SplitScore(song, video, (int)Math.Round(position / 10), a, b);
                if (double.IsNegativeInfinity(score)) continue;
                var moved = (TrimPiece[])pieces.Clone();
                moved[k + 1] = new TrimPiece(position, pieces[k + 1].OffsetMs);
                if (TrimPlan.ToTargets(moved, songMs, 0, videoMs, speed, out _) != null) continue;
                kept.Add(position);
                alternatives.Add(new TrimPlanOption(moved, k + 1, score,
                    Tag(false, result.Confidence, score, result.Cuts[k].Score), span.StartMs, span.EndMs));
            }
            if (kept.Count > 0 && first < 0) first = k;
        }

        if (first < 0) first = 0;
        var planShared = result.Shared[first];
        result.Plans.Add(new TrimPlanOption(pieces, first + 1, result.Cuts[first].Score,
            Tag(true, result.Confidence, result.Cuts[first].Score, result.Cuts[first].Score),
            planShared?.StartMs, planShared?.EndMs));
        result.Plans.AddRange(alternatives.OrderByDescending(plan => plan.Score).Take(MaxPlans - 1));
    }

    // 3 s windows on a 1 s hop that match both alignments at 0.6 or more. A run of them counts when its span (from the
    // first window's centre to the last one's) is at least 5 s and holds, or comes within 1 s of, Auto's cut.
    private static (double StartMs, double EndMs)? SharedStretch(float[] song, float[] video, int a, int b,
        double lowMs, double highMs, double cutMs, CancellationToken token)
    {
        const int window = 3 * SyncSettings.FramesPerSecond;
        var first = (int)Math.Ceiling(lowMs / 1000);
        var last = (int)Math.Floor(highMs / 1000) - 3;
        var spans = new List<(double StartMs, double EndMs)>();
        var runStart = -1;
        var runEnd = -1;
        for (var t = first; t <= last + 1; t++)
        {
            token.ThrowIfCancellationRequested();
            var start = t * SyncSettings.FramesPerSecond;
            var qualifies = t <= last && Ncc(song, video, start, window, a) >= SharedMinScore &&
                Ncc(song, video, start, window, b) >= SharedMinScore;
            if (qualifies)
            {
                if (runStart < 0) runStart = t;
                runEnd = t;
            }
            else if (runStart >= 0)
            {
                spans.Add((runStart * 1000 + 1500, runEnd * 1000 + 1500));
                runStart = -1;
            }
        }

        var counted = spans.Where(span => span.EndMs - span.StartMs >= 5000 &&
            cutMs >= span.StartMs - 1000 && cutMs <= span.EndMs + 1000).ToList();
        if (counted.Count == 0) return null;
        return counted.OrderBy(span => Math.Max(0, Math.Max(span.StartMs - cutMs, cutMs - span.EndMs)))
            .ThenByDescending(span => span.EndMs - span.StartMs).First();
    }

    // Align refines one rough jump. Stage 1 finds the best offset within 6 s of it, scored on up to 12 s of song after
    // the cut. Stage 2 places the cut between the previous piece's offset and that one, like Auto's cut search.
    public static Task<TrimAlignResult> AlignCutAsync(string ffmpegPath, string songPath, string videoPath, float speed,
        IReadOnlyList<TrimPiece> pieces, int index, CancellationToken token, bool useCache = false) => Task.Run(async () =>
    {
        if (index < 1 || index >= pieces.Count) return new TrimAlignResult { Reason = "no cut selected" };
        var (analysis, song, video) = await SyncAnalyzer.AnalyzeEnvelopesAsync(ffmpegPath, songPath, videoPath, speed,
            token, useCache: useCache).ConfigureAwait(false);
        return Align(song, video, analysis.SongSeconds * 1000, analysis.VideoSeconds * 1000, speed, pieces, index,
            token);
    }, token);

    private static TrimAlignResult Align(float[] song, float[] video, double songMs, double videoMs, float speed,
        IReadOnlyList<TrimPiece> pieces, int index, CancellationToken token)
    {
        const int window = 6 * SyncSettings.FramesPerSecond;
        var result = new TrimAlignResult();
        var step = 10.0 * speed;
        var cut = pieces[index].SongStartMs;
        var rough = pieces[index].OffsetMs;
        var before = pieces[index - 1].OffsetMs;
        var hasNext = index + 1 < pieces.Count;
        var songEnd = Math.Min(songMs, song.Length * 10.0);
        var nextCut = hasNext ? pieces[index + 1].SongStartMs : songEnd;

        // Stage 1: the jump offset, on the envelope-frame grid, inside (previous offset, next offset].
        var start = (int)Math.Round(cut / 10);
        var stop = (int)Math.Round(Math.Min(Math.Min(cut + 12000, nextCut), songEnd) / 10);
        if (stop - start < 4 * SyncSettings.FramesPerSecond)
        {
            result.Reason = "less than 4 s of song after the cut";
            return result;
        }
        var lagLow = (int)Math.Ceiling((rough - 6000) / step);
        var lagHigh = (int)Math.Floor((rough + 6000) / step);
        var lagB = 0;
        var candidates = 0;
        for (var lag = lagLow; lag <= lagHigh; lag++)
        {
            token.ThrowIfCancellationRequested();
            var offset = lag * step;
            if (offset <= before || hasNext && offset > pieces[index + 1].OffsetMs) continue;
            candidates++;
            var score = Ncc(song, video, start, stop - start, lag);
            if (score > result.JumpScore)
            {
                result.JumpScore = score;
                lagB = lag;
            }
        }
        if (candidates == 0 || double.IsNegativeInfinity(result.JumpScore))
        {
            result.Reason = candidates == 0 ? "no jump offset between the neighbouring pieces" : "no scorable jump offset";
            return result;
        }

        // Stage 2: the cut position, at least 1 s from the neighbouring cuts and the song's ends, with both 6 s windows
        // inside the song and the video.
        var lagA = Lag(before, speed);
        var previousCut = pieces[index - 1].SongStartMs;
        var low = (int)Math.Ceiling(Math.Max(cut - 10000, Math.Max(previousCut, 0) + 1000) / 10);
        var high = (int)Math.Floor(Math.Min(cut + 10000, Math.Min(nextCut, songEnd) - 1000) / 10);
        low = Math.Max(low, Math.Max(window, Math.Max(window - lagA, -lagB)));
        high = Math.Min(high, Math.Min(song.Length - window, Math.Min(video.Length - lagA, video.Length - window - lagB)));
        if (high < low)
        {
            result.Reason = "no room for the cut";
            return result;
        }
        var scores = new double[high - low + 1];
        var best = 0;
        for (var i = 0; i < scores.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            scores[i] = SplitScore(song, video, low + i, lagA, lagB);
            if (scores[i] > scores[best]) best = i;
        }
        if (double.IsNegativeInfinity(scores[best]))
        {
            result.Reason = "no scorable cut position";
            return result;
        }
        var first = best;
        var last = best;
        while (first > 0 && scores[first - 1] >= scores[best] - 0.003) first--;
        while (last + 1 < scores.Length && scores[last + 1] >= scores[best] - 0.003) last++;
        result.SongStartMs = (2 * low + first + last) * 5.0;
        result.OffsetMs = Math.Round(lagB * step);
        result.CutScore = scores[best];
        if (result.JumpScore < AlignMinScore)
        {
            result.Reason = "the best jump offset scores under 0.6";
            return result;
        }
        var aligned = pieces.ToArray();
        aligned[index] = new TrimPiece(result.SongStartMs, result.OffsetMs);
        if (TrimPlan.ToTargets(aligned, songMs, 0, videoMs, speed, out _) is { } invalid)
        {
            result.Reason = invalid;
            return result;
        }
        result.Ok = true;
        return result;
    }

    private static int Lag(double offsetMs, float speed) => (int)Math.Round(offsetMs / (10 * speed));

    private static bool Sustained(SyncSlice first, SyncSlice second) =>
        first.Valid && second.Valid && first.Score >= 0.6 && second.Score >= 0.6 &&
        Math.Abs(first.OffsetMs - second.OffsetMs) <= 30;

    private static bool Supports(SyncSlice slice, double incumbent,
        Dictionary<SyncSlice, (float[] Scores, int Zero)> all, float speed)
    {
        var (scores, zero) = all[slice];
        var lag = (long)Math.Round(incumbent / (10 * speed));
        return SyncAnalyzer.ScoreNear(scores, zero + lag, SyncSettings.SliceAgreementFrames) >=
            SyncSettings.SliceConsistentRatio * slice.Score;
    }

    private static (double SongMs, double Score, double PlateauMs, double LowMs, double HighMs)? FindCut(float[] song,
        float[] video, SyncSlice last, SyncSlice first, double before, double after, float speed, CancellationToken token)
    {
        const int window = 6 * SyncSettings.FramesPerSecond;
        var low = Math.Max(window, (int)Math.Round((last.EndSeconds - 10) * SyncSettings.FramesPerSecond));
        var high = Math.Min(song.Length - window, (int)Math.Round((first.StartSeconds + 10) * SyncSettings.FramesPerSecond));
        if (high < low) return null;
        var a = (int)Math.Round(before / (10 * speed));
        var b = (int)Math.Round(after / (10 * speed));
        var scores = new double[high - low + 1];
        var best = 0;
        for (var i = 0; i < scores.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            scores[i] = SplitScore(song, video, low + i, a, b);
            if (scores[i] > scores[best]) best = i;
        }
        if (double.IsNegativeInfinity(scores[best])) return null;
        var start = best;
        var end = best;
        while (start > 0 && scores[start - 1] >= scores[best] - 0.003) start--;
        while (end + 1 < scores.Length && scores[end + 1] >= scores[best] - 0.003) end++;
        return ((2 * low + start + end) * 5.0, scores[best], (end - start) * 10.0, low * 10.0, high * 10.0);
    }

    // The cut search's score: the 6 s before the cut against the earlier alignment, the 6 s after it against the later.
    private static double SplitScore(float[] song, float[] video, int cut, int before, int after)
    {
        const int window = 6 * SyncSettings.FramesPerSecond;
        return (Ncc(song, video, cut - window, window, before) + Ncc(song, video, cut, window, after)) / 2;
    }

    private static double Ncc(float[] song, float[] video, int start, int length, int lag)
    {
        if (start < 0 || start + length > song.Length || start + lag < 0 || start + length + lag > video.Length)
            return double.NegativeInfinity;
        double cross = 0, songEnergy = 0, videoEnergy = 0;
        for (var i = start; i < start + length; i++)
        {
            double a = song[i], b = video[i + lag];
            cross += a * b;
            songEnergy += a * a;
            videoEnergy += b * b;
        }
        return songEnergy > 0 && videoEnergy > 0 ? cross / Math.Sqrt(songEnergy * videoEnergy) : double.NegativeInfinity;
    }
}
