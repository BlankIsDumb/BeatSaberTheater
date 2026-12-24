using System;
using System.Collections.Generic;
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
    private static string? _customLevelsRoot;
    private static string? _theaterOstRoot;
    private static string? _libraryRoot;
    private static string? _stagingRoot;
    private static string? _trimStagingRoot;

    public static string CustomLevelsRoot =>
        _customLevelsRoot ??= Path.Combine(UnityGame.InstallPath, "Beat Saber_Data", "CustomLevels");
    public static string TheaterOstRoot => _theaterOstRoot ??= Path.Combine(CustomLevelsRoot, "TheaterOSTVideos");
    public static string LibraryRoot => _libraryRoot ??= Path.Combine(CustomLevelsRoot, "TheaterLibrary");
    public static string StagingRoot => _stagingRoot ??= Path.Combine(LibraryRoot, "_staging");
    public static string TrimStagingRoot => _trimStagingRoot ??= Path.Combine(LibraryRoot, "_trimstaging");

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

    // The folder names directly under TheaterOSTVideos and TheaterOSTVideos/_byid, listed once, so a scan over every
    // level probes only the levels whose binding folder exists. Names come from PrimaryBindingDir and
    // FallbackBindingDir, so a lookup answers what a File.Exists probe in that folder would.
    internal sealed class BindingFolderIndex
    {
        private readonly HashSet<string> _primary;
        private readonly HashSet<string> _byId;

        private BindingFolderIndex(HashSet<string> primary, HashSet<string> byId)
        {
            _primary = primary;
            _byId = byId;
        }

        // Null when a listing failed for any reason other than a missing folder.
        public static BindingFolderIndex? Capture(out Exception? error)
        {
            error = null;
            try
            {
                return new BindingFolderIndex(List(TheaterOstRoot), List(Path.Combine(TheaterOstRoot, "_byid")));
            }
            catch (Exception e)
            {
                error = e;
                return null;
            }

            static HashSet<string> List(string root)
            {
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                try
                {
                    foreach (var dir in Directory.EnumerateDirectories(root)) names.Add(Path.GetFileName(dir));
                }
                catch (DirectoryNotFoundException) { names.Clear(); }
                return names;
            }
        }

        public bool HasPrimary(string primaryDir) => _primary.Contains(Path.GetFileName(primaryDir));

        public bool HasFallback(string levelId, out string? fallbackDir)
        {
            fallbackDir = null;
            if (_byId.Count == 0) return false;
            var dir = FallbackBindingDir(levelId);
            if (!_byId.Contains(Path.GetFileName(dir))) return false;
            fallbackDir = dir;
            return true;
        }
    }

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
