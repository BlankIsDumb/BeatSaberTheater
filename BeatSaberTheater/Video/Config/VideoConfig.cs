using System;
using System.Collections.Generic;
using BeatSaberTheater.Download;
using BeatSaberTheater.Library;
using BeatSaberTheater.Models;
using BeatSaberTheater.Util;
using BeatSaberTheater.Settings;
using BeatSaberTheater.Video.Selection;
using Newtonsoft.Json;

namespace BeatSaberTheater.Video.Config;

public enum ConfigKind { None, User, Mapper, Playlist, Bundled, Authoring }

[Serializable]
[JsonObject(ItemNullValueHandling = NullValueHandling.Ignore)]
public class VideoConfig
{
    public bool? allowCustomPlatform;
    public string? author;
    public float? bloom;
    public bool? bundledConfig;
    public bool? colorBlending;
    public bool? configByMapper;
    public bool? curveYAxis;
    public bool? disableDefaultModifications;
    public int duration; //s
    public float? endVideoAt;
    public string? environmentName;
    public bool? forceEnvironmentModifications;
    public bool? loop;
    public bool? mergePropGroups;
    public int offset; //ms, on the original video timeline
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public TrimSpec? trim;
    [JsonIgnore] internal OverlayTrimMode OverlayTrimMode;
    [JsonIgnore] internal bool SourceHasTrim;
    public float? playbackSpeed; // multiplier, 1 = normal speed
    public float? screenHeight;
    public float? screenCurvature;
    public SerializableVector3? screenPosition;
    public SerializableVector3? screenRotation;
    public int? screenSubsurfaces;
    public string? title;
    public bool? transparency;
    public UserSettings? userSettings;
    public string? videoFile;
    public string? videoID;
    public string? videoUrl;

    public ScreenConfig[]? additionalScreens;
    public ColorCorrection? colorCorrection;
    public EnvironmentModification[]? environment;
    public Vignette? vignette;

    [JsonIgnore][NonSerialized] public float DownloadProgress;
    [JsonIgnore][NonSerialized] public float? ConvertingProgress;
    [JsonIgnore][NonSerialized] public DownloadState DownloadState;
    [JsonIgnore][NonSerialized] public string? ErrorMessage;
    [JsonIgnore][NonSerialized] public ConfigKind Kind;
    [JsonIgnore][NonSerialized] public string? SourceDir;
    [JsonIgnore][NonSerialized] public string? BindingDir;
    [JsonIgnore][NonSerialized] public string? ConfigFilePath;
    [JsonIgnore][NonSerialized] public VideoSource Source = VideoSource.None;
    [JsonIgnore][NonSerialized] public int SourceBaselineOffset;
    [JsonIgnore][NonSerialized] public float SourceBaselineSpeed;
    [JsonIgnore][NonSerialized] public bool IsWipLevel;
    [JsonIgnore][NonSerialized] public string? LevelId;
    [JsonIgnore][NonSerialized] public int SelectionGeneration;
    [JsonIgnore][NonSerialized] public Resolution Resolution = new(ResolveState.None, VideoFormats.Format.Mp4);
    [JsonIgnore][NonSerialized] public bool PlaybackDisabledByMissingSuggestion;

    [JsonProperty("downloadedFormats")] public Dictionary<VideoFormats.Format, string> DownloadedFormats { get; set; } = new();

    public bool ShouldSerializeDownloadedFormats() => DownloadedFormats.Count > 0;

    [JsonIgnore] public string? ResolvedPath => Resolution?.State == ResolveState.Present ? Resolution.Path : null;

    [JsonIgnore] public bool IsOverlayBacked => Kind is ConfigKind.Mapper or ConfigKind.Playlist or ConfigKind.Bundled;

    [JsonIgnore]
    public bool EnvironmentModified => (environment != null && environment.Length > 0) || screenPosition != null ||
                                       screenHeight != null;

    [JsonIgnore]
    public bool IsDownloading => DownloadState == DownloadState.Preparing ||
                                 DownloadState == DownloadState.Downloading ||
                                 DownloadState == DownloadState.DownloadingVideo ||
                                 DownloadState == DownloadState.DownloadingAudio;

    [JsonIgnore] public bool IsOfficialConfig => configByMapper is true;

    [JsonIgnore]
    public bool IsPlayable => DownloadState == DownloadState.Downloaded &&
                              !PlaybackDisabledByMissingSuggestion;

    [JsonIgnore] public float PlaybackSpeed => playbackSpeed ?? 1;

    [JsonIgnore]
    public bool TransparencyEnabled => transparency == null ||
                                       (transparency != null && !transparency.Value);

    public VideoConfig()
    {
        //Intentionally empty. Used as ctor for JSON deserializer
        // Ensure DownloadedFormats is initialized as a new instance
        DownloadedFormats = new Dictionary<VideoFormats.Format, string>();
    }

    public VideoConfig(YTResult searchResult)
    {
        videoID = searchResult.ID;
        title = searchResult.Title;
        author = searchResult.Author;
        duration = searchResult.Duration;

        playbackSpeed = 1f;
    }

    public float GetOffsetInSec()
    {
        return GetOffsetInSec(offset);
    }

    internal float GetOffsetInSec(int storedOffset) =>
        (float)((storedOffset - (double)Resolution.TrimShiftMs) / 1000);

    internal float? GetPlaybackEnd()
    {
        return Resolution.IsTrimmed ? null : endVideoAt;
    }

}
