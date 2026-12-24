using System;
using System.IO;
using BeatSaberTheater.Util;
using Newtonsoft.Json;

namespace BeatSaberTheater.Video.Config;

public class VideoOverlay
{
    public string sourceIdentity = "";
    public int offset;
    public float playbackSpeed = 1f;
    public bool customOffset;
    public bool videoOff;
    public bool offOnly;
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public TrimSpec? trim;
    [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)] public bool trimCleared;

    // Applying the same identity and switch rules here keeps catalog usage consistent with playback.
    internal bool Matches(VideoConfig config) => !string.IsNullOrEmpty(sourceIdentity) &&
        string.Equals(sourceIdentity, config.Source.Identity, StringComparison.Ordinal);

    internal bool Apply(VideoConfig config)
    {
        if (!Matches(config)) return false;
        if (!offOnly)
        {
            config.offset = offset;
            config.playbackSpeed = playbackSpeed;
            (config.userSettings ??= new UserSettings()).customOffset = customOffset;
            if (trimCleared)
            {
                config.trim = null;
                config.OverlayTrimMode = OverlayTrimMode.Clear;
            }
            else if (trim is { IsValid: true })
            {
                config.trim = trim;
                config.OverlayTrimMode = OverlayTrimMode.Replace;
            }
        }
        return videoOff;
    }

    internal const string FileName = "theater-overlay.json";
    internal enum ReadStatus { Missing, Ok, Failed }

    internal static ReadStatus TryRead(string path, out VideoOverlay? overlay, LoggingService? log)
    {
        overlay = null;
        try
        {
            overlay = JsonConvert.DeserializeObject<VideoOverlay>(File.ReadAllText(path))
                ?? throw new JsonException("The video overlay is empty.");
            TrimSpec.WarnInvalid(overlay.trim, path, log);
            // Clear wins on read. Normalising here makes every writer that re-serialises it produce one mode.
            if (overlay.trimCleared) overlay.trim = null;
            return ReadStatus.Ok;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return ReadStatus.Missing;
        }
        catch (Exception e)
        {
            log?.Debug(e.ToString());
            return ReadStatus.Failed;
        }
    }
}
