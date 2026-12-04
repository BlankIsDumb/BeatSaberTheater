using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using BeatSaberTheater.Settings;
using BeatSaberTheater.Video.Config;

namespace BeatSaberTheater.Library;

public enum VideoSourceKind { None, YouTube, Url, LocalOnly, Unsupported }
public enum LocalBase { Map, Binding }

public sealed class VideoSource
{
    internal static readonly VideoSource None = new(VideoSourceKind.None);
    private static readonly VideoSource Unsupported = new(VideoSourceKind.Unsupported);

    private VideoSource(VideoSourceKind kind, string? id = null, string? url = null, string? key = null,
        string? identity = null, string? localPath = null, string? explicitPath = null, bool youtubeHost = false)
    {
        Kind = kind;
        YouTubeId = id;
        DownloadUrl = url;
        AssetKey = key;
        Identity = identity ?? key;
        LocalPath = localPath;
        ExplicitPath = explicitPath;
        IsYouTubeHost = youtubeHost;
    }

    public VideoSourceKind Kind { get; }
    public string? YouTubeId { get; }
    public string? DownloadUrl { get; }
    public string? AssetKey { get; }
    public string? Identity { get; }
    public string? LocalPath { get; }
    public bool IsDownloadable => Kind is VideoSourceKind.YouTube or VideoSourceKind.Url;

    // An explicit edit can coexist with a downloadable source. The resolver always tries it first.
    internal string? ExplicitPath { get; }
    internal bool IsYouTubeHost { get; }

    public static VideoSource Parse(VideoConfig config, string? declaringDir, LocalBase localBase)
    {
        var file = config.videoFile?.Trim() ?? "";
        var explicitPath = FullLocalPath(file, declaringDir);
        var url = config.videoUrl?.Trim() ?? "";
        if (url.Length != 0)
        {
            if (url.Any(char.IsWhiteSpace) || url.Contains("\"")) return UnsupportedWithPath(explicitPath, declaringDir, localBase);
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
                (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) && IsYoutubeHost(uri.Host))
            {
                var aliasId = AliasId(uri);
                return aliasId == null ? FromUrl(url, explicitPath, true) : FromId(aliasId, explicitPath, declaringDir, localBase);
            }

            if (url.StartsWith("https://www.dailymotion.com/", StringComparison.Ordinal) ||
                url.StartsWith("https://www.facebook.com/", StringComparison.Ordinal) ||
                url.StartsWith("https://www.bilibili.com/", StringComparison.Ordinal) ||
                url.StartsWith("https://vimeo.com/", StringComparison.Ordinal))
                return FromUrl(url, explicitPath, false);

            return UnsupportedWithPath(explicitPath, declaringDir, localBase);
        }

        var id = config.videoID?.Trim() ?? "";
        if (id.Length != 0) return FromId(id, explicitPath, declaringDir, localBase);

        if (file.Length != 0) return FromLocal(file, explicitPath, declaringDir, localBase, explicitPath);

        foreach (var format in new[] { VideoFormats.Format.Mp4, VideoFormats.Format.Vp9, VideoFormats.Format.Webm })
        {
            if (config.DownloadedFormats != null && config.DownloadedFormats.TryGetValue(format, out var path))
                return FromLocal(path ?? "", FullLocalPath(path ?? "", Directory.GetCurrentDirectory()), declaringDir, localBase, null);
        }

        return None;
    }

    private static bool IsYoutubeHost(string host) => host.ToLowerInvariant() is
        "youtube.com" or "www.youtube.com" or "m.youtube.com" or "music.youtube.com" or "youtu.be";

    // null means this is a generic URL. An empty or malformed ID on a known alias is Unsupported.
    private static string? AliasId(Uri uri)
    {
        var path = uri.AbsolutePath;
        if (string.Equals(uri.Host, "youtu.be", StringComparison.OrdinalIgnoreCase))
            return path.Length > 1 ? path.Substring(1) : null;

        if (path == "/watch")
        {
            foreach (var part in uri.Query.TrimStart(new[] { '?' }).Split(new[] { '&' }))
            {
                var equals = part.IndexOf('=');
                var name = equals < 0 ? part : part.Substring(0, equals);
                if (name == "v") return equals < 0 ? "" : part.Substring(equals + 1);
            }
        }

        foreach (var prefix in new[] { "/shorts/", "/embed/", "/live/", "/v/" })
        {
            if (path.StartsWith(prefix, StringComparison.Ordinal)) return path.Substring(prefix.Length);
        }

        return null;
    }

    private static VideoSource UnsupportedWithPath(string? path, string? dir, LocalBase localBase) =>
        path == null ? Unsupported : new VideoSource(VideoSourceKind.Unsupported,
            identity: LocalIdentity(path, dir, localBase), explicitPath: path);

    private static VideoSource FromId(string id, string? path, string? dir, LocalBase localBase) => YouTubeKey.IsValidId(id)
        ? new VideoSource(VideoSourceKind.YouTube, id, "https://www.youtube.com/watch?v=" + id, YouTubeKey.FromId(id),
            explicitPath: path, youtubeHost: true)
        : UnsupportedWithPath(path, dir, localBase);

    private static VideoSource FromUrl(string url, string? path, bool youtubeHost) =>
        new(VideoSourceKind.Url, url: url, key: "url-" + AtomicFile.Sha256Hex(Encoding.UTF8.GetBytes(url)).Substring(0, 32),
            explicitPath: path, youtubeHost: youtubeHost);

    private static string? FullLocalPath(string file, string? declaringDir)
    {
        if (file.Length == 0) return null;
        try
        {
            if (Path.IsPathRooted(file)) return Path.GetFullPath(file);
            return declaringDir == null ? null : Path.GetFullPath(Path.Combine(declaringDir, file));
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or IOException or System.Security.SecurityException)
        {
            return null;
        }
    }

    private static VideoSource FromLocal(string file, string? path, string? dir, LocalBase localBase, string? explicitPath) =>
        new(VideoSourceKind.LocalOnly,
            identity: path == null ? "local:unresolved:" + file.Trim().ToLowerInvariant() : LocalIdentity(path, dir, localBase),
            localPath: path, explicitPath: explicitPath);

    private static string LocalIdentity(string path, string? dir, LocalBase localBase)
    {
        if (dir != null && LibraryPaths.IsUnder(dir, path))
            return "local:" + (localBase == LocalBase.Map ? "map:" : "binding:") +
                Normalize(path.Substring(LibraryPaths.DirectoryPrefix(dir).Length));

        return "local:abs:" + Normalize(path);
    }

    private static string Normalize(string path) => path.Replace('\\', '/').ToLowerInvariant();
}

internal static class YouTubeKey
{
    private const string Alphabet = "abcdefghijklmnopqrstuvwxyz234567";
    private static readonly Regex IdPattern = new(@"\A[A-Za-z0-9_-]{11}\z", RegexOptions.CultureInvariant);

    internal static bool IsValidId(string id) => IdPattern.IsMatch(id);

    // dQw4w9WgXcQ -> yt-mrixondxhflwowddke
    // a-B_c1D2e3F -> yt-mewuex3dgfcdezjtiy
    // https://vimeo.com/76979871 -> url-8278bc17c527aca858ac645e87ca5c6b
    // https://www.bilibili.com/video/BV1xx411c7mD -> url-55c672b09fd3068079ee44cd9f013375
    // custom_level_86DFF1381C8C5EE5ACC69223DA414C31B77DC257 -> caaebdaabdc8af4c8dd04eca49536e5e
    public static string FromId(string id)
    {
        var key = new StringBuilder("yt-");
        var buffer = 0;
        var bits = 0;
        foreach (var value in Encoding.ASCII.GetBytes(id))
        {
            buffer = (buffer << 8) | value;
            bits += 8;
            while (bits >= 5)
            {
                bits -= 5;
                key.Append(Alphabet[(buffer >> bits) & 31]);
            }
        }

        if (bits > 0) key.Append(Alphabet[(buffer << (5 - bits)) & 31]);
        return key.ToString();
    }

    public static bool TryDecode(string key, out string id)
    {
        id = "";
        if (key.Length != 21 || !key.StartsWith("yt-", StringComparison.Ordinal)) return false;

        var buffer = 0;
        var bits = 0;
        var decoded = new StringBuilder(11);
        for (var i = 3; i < key.Length; i++)
        {
            var value = Alphabet.IndexOf(key[i]);
            if (value < 0) return false;
            buffer = (buffer << 5) | value;
            bits += 5;
            if (bits < 8) continue;
            bits -= 8;
            decoded.Append((char)((buffer >> bits) & 255));
        }

        var candidate = decoded.ToString();
        if (!IsValidId(candidate) || FromId(candidate) != key) return false;
        id = candidate;
        return true;
    }
}
