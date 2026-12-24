using System.IO;
using BeatSaberTheater.Library;
using BeatSaberTheater.Settings;
using BeatSaberTheater.Video.Config;
using Format = BeatSaberTheater.Settings.VideoFormats.Format;

namespace BeatSaberTheater.Video.Selection;

internal static class MediaResolver
{
    public static Resolution Resolve(VideoConfig effective, Format format, AssetLibrary library, DownloadRegistry registry)
    {
        if (effective.Source.AssetKey is { } parent && TrimSpec.EffectiveTrim(effective) is { } trim)
        {
            if (format != Format.Mp4)
                return new Resolution(ResolveState.Unsupported, format, message: "Trimmed videos need the MP4 format", isTrimmed: true);
            var trimKey = TrimSpec.EffectiveAssetKey(effective)!;
            switch (library.GetTrimState(effective.Source, trimKey, trim))
            {
                case AssetFolderState.Verified:
                    return new Resolution(ResolveState.Present, format, LibraryPaths.AssetMediaPath(trimKey, format),
                        MediaOwner.Library, trimShiftMs: (int)trim.Keep[0].StartMs, isTrimmed: true);
                case AssetFolderState.Unverifiable:
                    return new Resolution(ResolveState.Blocked, format, message: AssetLibrary.BlockedMessage, isTrimmed: true);
                case AssetFolderState.Empty:
                    // A matching manifest whose video is gone: Missing, like Absent, so Render trim can restore it.
                    break;
            }
            if (registry.TryGetJob(parent, format, out _))
                return new Resolution(ResolveState.Downloading, format, isTrimmed: true);
            var present = library.TrimParent(effective.Source, out _) == AssetFolderState.Verified;
            return new Resolution(ResolveState.Missing, format, message: present
                ? "Trimmed video missing. Render it again." : "Trimmed video missing. Download the full video first.",
                isTrimmed: true);
        }
        if (ExplicitMediaPath(effective, format) is { } path) return ExplicitMedia(path, format);

        var source = effective.Source;
        if (source.AssetKey is { } key)
        {
            if (library.TryGetPresent(source, format, out var assetPath))
                return new Resolution(ResolveState.Present, format, assetPath, MediaOwner.Library);
            if (library.GetState(source) == AssetFolderState.Unverifiable)
                return new Resolution(ResolveState.Blocked, format, message: AssetLibrary.BlockedMessage);
            if (registry.TryGetJob(key, format, out _))
                return new Resolution(ResolveState.Downloading, format);
            return new Resolution(ResolveState.Missing, format, message: registry.GetLastError(key, format));
        }

        return source.Kind switch
        {
            VideoSourceKind.LocalOnly => new Resolution(ResolveState.MissingLocal, format, message: LocalMessage(source)),
            VideoSourceKind.Unsupported => new Resolution(ResolveState.Unsupported, format, message: "Video site not supported"),
            _ => new Resolution(ResolveState.None, format)
        };
    }

    internal static string? ExplicitMediaPath(VideoConfig effective, Format format)
    {
        // A config file can hold "downloadedFormats": null, which deserializes to null despite the initializer.
        if (effective.DownloadedFormats != null && effective.DownloadedFormats.TryGetValue(format, out var path) &&
            path != null && IsMatchingFile(path, format))
            return path;
        return effective.Source.ExplicitPath is { } explicitPath && IsMatchingFile(explicitPath, format)
            ? explicitPath : null;
    }

    private static bool IsMatchingFile(string path, Format format) =>
        LibraryPaths.FormatOfPath(path) == format && File.Exists(path);

    private static Resolution ExplicitMedia(string path, Format format) => new(ResolveState.Present, format, path,
        LibraryPaths.IsTheaterLegacyMedia(path) ? MediaOwner.TheaterLegacy : MediaOwner.PlaybackOnly);

    private static string LocalMessage(VideoSource source)
    {
        if (source.LocalPath is not { } path || !File.Exists(path)) return "Local video missing";
        return LibraryPaths.FormatOfPath(path) is { } format
            ? $"Local video needs format {VideoFormats.ToName(format)}"
            : "Local video format not supported";
    }
}
