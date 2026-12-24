using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace BeatSaberTheater.Sync.Trim;

public readonly struct TrimRange
{
    public TrimRange(long startMs, long endMs)
    {
        StartMs = startMs;
        EndMs = endMs;
    }

    public readonly long StartMs;
    public readonly long EndMs;
}

internal static class TrimRanges
{
    public const int MaxPieces = 32;

    public static bool Validate(IReadOnlyList<TrimRange> ranges)
    {
        if (ranges.Count == 0 || ranges.Count > MaxPieces) return false;
        long previous = 0;
        foreach (var range in ranges)
        {
            if (range.StartMs < previous || range.EndMs <= range.StartMs ||
                range.EndMs - range.StartMs < 1000)
                return false;
            previous = range.EndMs;
        }
        return true;
    }

    public static string ToCanonicalString(this IReadOnlyList<TrimRange> ranges) => string.Join(";",
        ranges.Select(range => FormattableString.Invariant($"{range.StartMs}:{range.EndMs}")));

    public static string Key(string parent, IReadOnlyList<TrimRange> ranges)
    {
        using var hash = SHA256.Create();
        var bytes = hash.ComputeHash(Encoding.UTF8.GetBytes(parent + "|mp4|" + ranges.ToCanonicalString()));
        var hex = new StringBuilder(16);
        for (var i = 0; i < 8; i++) hex.Append(bytes[i].ToString("x2", CultureInfo.InvariantCulture));
        return parent + "-t" + hex;
    }

    public static bool Same(IReadOnlyList<TrimRange> first, IReadOnlyList<TrimRange> second) =>
        first.Count == second.Count && first.Zip(second,
            (a, b) => a.StartMs == b.StartMs && a.EndMs == b.EndMs).All(equal => equal);
}
