using System;
using System.IO;
using System.Text;
using BeatSaberTheater.Settings;
using BeatSaberTheater.Util;
using BeatSaberTheater.Video;
using BeatSaberTheater.Video.Config;
using IPA.Utilities;

namespace BeatSaberTheater.Library;

internal static class LibraryPaths
{
    public static string CustomLevelsRoot => Path.Combine(UnityGame.InstallPath, "Beat Saber_Data", "CustomLevels");
    public static string TheaterOstRoot => Path.Combine(CustomLevelsRoot, "TheaterOSTVideos");
    public static string LibraryRoot => Path.Combine(CustomLevelsRoot, "TheaterLibrary");
    public static string StagingRoot => Path.Combine(LibraryRoot, "_staging");
    public static string TrimStagingRoot => Path.Combine(LibraryRoot, "_trimstaging");

    public static string AssetDir(string key) => Path.Combine(LibraryRoot, key);
    public static string AssetMediaPath(string key, VideoFormats.Format format) =>
        Path.Combine(AssetDir(key), "video" + VideoFormats.GetFileExtension(format));

    public static string PrimaryBindingDir(BeatmapLevel level)
    {
        var name = TheaterFileHelpers.ReplaceIllegalFilesystemChars(level.songName.Trim());
        return Path.Combine(TheaterOstRoot, $"{name} - {level.levelID}");
    }

    public static string FallbackBindingDir(string levelId) =>
        Path.Combine(TheaterOstRoot, "_byid", AtomicFile.Sha256Hex(Encoding.UTF8.GetBytes(levelId)).Substring(0, 32));

    internal static bool HasBinding(string dir) =>
        File.Exists(VideoLoader.GetConfigPath(dir)) || File.Exists(Path.Combine(dir, VideoOverlay.FileName));

    internal static string ChooseBindingDir(string primary, string fallback) =>
        HasBinding(primary) || !HasBinding(fallback) ? primary : fallback;

    internal static string DirectoryPrefix(string dir) =>
        Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

    public static bool IsUnder(string dir, string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .StartsWith(DirectoryPrefix(dir), StringComparison.OrdinalIgnoreCase);

    public static VideoFormats.Format? FormatOfPath(string path)
    {
        if (path.EndsWith(".vp9.mp4", StringComparison.OrdinalIgnoreCase)) return VideoFormats.Format.Vp9;
        if (path.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)) return VideoFormats.Format.Mp4;
        if (path.EndsWith(".webm", StringComparison.OrdinalIgnoreCase)) return VideoFormats.Format.Webm;
        return null;
    }

    internal static bool IsUnderOrEqual(string dir, string path) =>
        string.Equals(DirectoryPrefix(dir), DirectoryPrefix(path), StringComparison.OrdinalIgnoreCase) ||
        IsUnder(dir, path);

    internal static bool IsTheaterDownloadInMapFolder(string mapDir, string file)
    {
        try
        {
            if (FormatOfPath(file) == null ||
                IsUnderOrEqual(TheaterOstRoot, mapDir) || IsUnderOrEqual(LibraryRoot, mapDir) ||
                !string.Equals(DirectoryPrefix(Path.GetDirectoryName(Path.GetFullPath(file))!),
                    DirectoryPrefix(mapDir), StringComparison.OrdinalIgnoreCase)) return false;

            var mapAttributes = File.GetAttributes(mapDir);
            return (mapAttributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory &&
                (File.GetAttributes(file) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static bool IsTheaterLegacyMedia(string path)
    {
        try
        {
            if (FormatOfPath(path) == null || !IsUnder(TheaterOstRoot, path)) return false;
            var root = DirectoryPrefix(TheaterOstRoot);
            var segments = Path.GetFullPath(path).Substring(root.Length).Split(new[] { Path.DirectorySeparatorChar });
            var byId = string.Equals(segments[0], "_byid", StringComparison.OrdinalIgnoreCase);
            if (segments.Length != (byId ? 3 : 2)) return false;

            var current = root;
            foreach (var segment in segments)
            {
                current = Path.Combine(current, segment);
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return false;
            }

            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
