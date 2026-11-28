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

    internal const string FileName = "theater-overlay.json";
    internal enum ReadStatus { Missing, Ok, Failed }

    internal static ReadStatus TryRead(string path, out VideoOverlay? overlay, LoggingService? log)
    {
        overlay = null;
        try
        {
            overlay = JsonConvert.DeserializeObject<VideoOverlay>(File.ReadAllText(path))
                ?? throw new JsonException("The video overlay is empty.");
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
