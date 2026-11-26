using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using BeatSaberTheater.Library;

namespace BeatSaberTheater.Settings;

public static class VideoQuality
{
    public enum Mode
    {
        /*Q2160P = 2160,
        Q1440P = 1440,*/
        Q1080P = 1080,
        Q720P = 720,
        Q480P = 480
    }

    public static string ToName(Mode mode)
    {
        return (int)mode + "p";
    }

    public static string ToYoutubeDLFormat(VideoSource source, Mode quality)
    {
        var url = source.DownloadUrl;
        if (source.IsYouTubeHost || url?.StartsWith("https://vimeo.com/", StringComparison.Ordinal) == true ||
            url?.StartsWith("https://www.bilibili.com/", StringComparison.Ordinal) == true)
            return $"bestvideo[height<={(int)quality}][vcodec*=avc1]+bestaudio[acodec*=mp4]";
        if (url?.StartsWith("https://www.facebook.com/", StringComparison.Ordinal) == true)
            return "mp4";
        return $"best[height<={(int)quality}][vcodec*=avc1]";
    }

    // Native VP9 video with AAC audio, so the download can be merged into an mp4 without transcoding
    public static string ToYoutubeDLVp9Format(Mode quality)
    {
        return $"bestvideo[height<={(int)quality}][vcodec~='^vp0?9']+bestaudio[ext=m4a]";
    }

    public static Mode FromName(string mode)
    {
        var match = Regex.Match(mode, "^([0-9]{3,4})p.*");
        if (!match.Success) throw new ArgumentException("Video config is missing the video URL");
        var verticalResString = match.Groups[1].Value;
        if (verticalResString == null) throw new ArgumentOutOfRangeException(nameof(mode), mode, null);

        var verticalResInt = int.Parse(verticalResString);
        return (Mode)verticalResInt;
    }

    public static List<object> GetModeList()
    {
        var enumArray = Enum.GetValues(typeof(Mode));
        var enumArrayFormatted = new object[enumArray.Length];
        for (var i = 0; i < enumArray.Length; i++) enumArrayFormatted[i] = ToName((Mode)enumArray.GetValue(i));

        //Sort by descending quality
        var list = enumArrayFormatted.ToList();
        list.Reverse();
        return list;
    }
}
