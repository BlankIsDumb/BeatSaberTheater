using BeatSaberTheater.Settings;

namespace BeatSaberTheater.Video.Selection;

public enum ResolveState { None, Present, Downloading, Missing, MissingLocal, Unsupported, Blocked }
public enum MediaOwner { None, Library, TheaterLegacy, PlaybackOnly }

public sealed class Resolution
{
    internal Resolution(ResolveState state, VideoFormats.Format format, string? path = null,
        MediaOwner owner = MediaOwner.None, string? message = null, int trimShiftMs = 0, bool isTrimmed = false)
    {
        State = state;
        Format = format;
        Path = path;
        Owner = owner;
        Message = message;
        TrimShiftMs = trimShiftMs;
        IsTrimmed = isTrimmed;
    }

    public ResolveState State { get; }
    public string? Path { get; }
    public MediaOwner Owner { get; }
    public VideoFormats.Format Format { get; }
    public string? Message { get; }
    public int TrimShiftMs { get; }
    internal bool IsTrimmed { get; }
}
