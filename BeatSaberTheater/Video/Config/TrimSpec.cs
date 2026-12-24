using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using BeatSaberTheater.Sync.Trim;
using BeatSaberTheater.Util;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BeatSaberTheater.Video.Config;

internal enum OverlayTrimMode { Inherit, Replace, Clear }

[JsonConverter(typeof(TrimSpecConverter))]
public sealed class TrimSpec
{
    private static readonly ConcurrentDictionary<string, byte> Warned = new(StringComparer.OrdinalIgnoreCase);

    internal TrimSpec(IEnumerable<TrimRange> keep) => Keep = Array.AsReadOnly(keep.ToArray());

    public IReadOnlyList<TrimRange> Keep { get; }
    internal bool IsValid => TrimRanges.Validate(Keep) && Keep[0].StartMs <= int.MaxValue;
    internal static TrimSpec? EffectiveTrim(VideoConfig? config) => config?.trim is { IsValid: true } spec ? spec : null;
    internal static string? EffectiveAssetKey(VideoConfig? config) =>
        config?.Source.AssetKey is { } parent && EffectiveTrim(config) is { } spec
            ? TrimRanges.Key(parent, spec.Keep) : config?.Source.AssetKey;

    internal static void WarnInvalid(TrimSpec? spec, string? path, LoggingService? log)
    {
        if (spec is { IsValid: false } && path != null && log != null && Warned.TryAdd(path, 0))
            log.Warn($"Ignored invalid trim in {path}.");
    }
}

internal sealed class TrimSpecConverter : JsonConverter<TrimSpec>
{
    public override TrimSpec? ReadJson(JsonReader reader, Type objectType, TrimSpec? existingValue,
        bool hasExistingValue, JsonSerializer serializer)
    {
        if (reader.TokenType == JsonToken.Null) return null;
        try
        {
            return Parse(JToken.ReadFrom(reader));
        }
        catch (Exception)
        {
            return new TrimSpec(Array.Empty<TrimRange>());
        }
    }

    internal static TrimSpec Parse(JToken? token)
    {
        var invalid = new TrimSpec(Array.Empty<TrimRange>());
        if (token is not JObject obj || obj["keep"] is not JArray keep || keep.Count > TrimRanges.MaxPieces)
            return invalid;
        var result = new List<TrimRange>(keep.Count);
        foreach (var range in keep)
        {
            if (range is not JArray { Count: 2 } pair || !Integer(pair[0], out var start) ||
                !Integer(pair[1], out var end)) return invalid;
            result.Add(new TrimRange(start, end));
        }
        return new TrimSpec(result);
    }

    private static bool Integer(JToken value, out long integer)
    {
        integer = 0;
        return value.Type == JTokenType.Integer && long.TryParse(value.ToString(Formatting.None),
            NumberStyles.Integer, CultureInfo.InvariantCulture, out integer);
    }

    public override void WriteJson(JsonWriter writer, TrimSpec? value, JsonSerializer serializer)
    {
        if (value == null) { writer.WriteNull(); return; }
        writer.WriteStartObject();
        writer.WritePropertyName("keep");
        WriteKeep(writer, value.Keep);
        writer.WriteEndObject();
    }

    internal static void WriteKeep(JsonWriter writer, IReadOnlyList<TrimRange> keep)
    {
        writer.WriteStartArray();
        foreach (var range in keep)
        {
            writer.WriteStartArray();
            writer.WriteValue(range.StartMs);
            writer.WriteValue(range.EndMs);
            writer.WriteEndArray();
        }
        writer.WriteEndArray();
    }
}
