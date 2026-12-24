using System;
using System.Diagnostics;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using BeatSaberTheater.Screen.Interfaces;
using BeatSaberTheater.Util;
using BeatSaberTheater.Video.Config;
using BS_Utils.Utilities;
using UnityEngine;
using UnityEngine.Video;
using Zenject;

namespace BeatSaberTheater.Screen;

public class CustomVideoPlayer : MonoBehaviour
{
    [Inject] private PluginConfig _config = null!;
    [Inject] private ICurvedSurfaceFactory _curvedSurfaceFactory = null!;
    [Inject] private ICustomBloomPrePassFactory _customBloomPrePassFactory = null!;
    [Inject] private EasingHandler _easingHandler = null!;
    [Inject] private LoggingService _loggingService = null!;

    //Initialized by Awake()
    [NonSerialized] private VideoPlayer _player = null!;
    private AudioSource _videoPlayerAudioSource = null!;
    private ScreenManager _screenManager = null!;
    private Renderer _screenRenderer = null!;
    private RenderTexture _renderTexture = null!;
    private Material? _screenMaterial;

    private const string MAIN_TEXTURE_NAME = "_MainTex";
    private const string THEATER_TEXTURE_NAME = "_CinemaVideoTexture";
    private const string STATUS_PROPERTY_NAME = "_CinemaVideoIsPlaying";
    internal const float MAX_BRIGHTNESS = 0.92f;
    private float _limiterGain = 1f;
    private bool _showingTestTexture;
    // Full screen colour at fade value 1, scaled by the player's brightness setting. Fades, the light cast by the screen
    // and the bloom pre-pass all use this colour, so they dim along with it.
    private Color ScreenColorOn =>
        Color.white.ColorWithAlpha(0f) * (MAX_BRIGHTNESS * Mathf.Clamp(_config.ScreenBrightness, 0, 100) / 100f) *
        _limiterGain;
    private readonly Color _screenColorOff = Color.clear;
    private static int? _mainTex;
    private static int MainTex => _mainTex ??= Shader.PropertyToID(MAIN_TEXTURE_NAME);
    private static int? _theaterVideoTexture;
    private static int TheaterVideoTexture => _theaterVideoTexture ??= Shader.PropertyToID(THEATER_TEXTURE_NAME);
    private static int? _theaterStatusProperty;
    private static int TheaterStatusProperty => _theaterStatusProperty ??= Shader.PropertyToID(STATUS_PROPERTY_NAME);
    private string _currentlyPlayingVideo = "";
    private readonly Stopwatch _firstFrameStopwatch = new();

    private const float MAX_VOLUME = 0.28f; //Don't ask, I don't know either.
    [NonSerialized] private float _volumeScale = 1.0f;
    private bool _muted = true;
    private bool _bodyVisible;
    private bool _waitingForFadeOut;

    internal event Action? stopped;
    private static readonly Regex[] ErrorPaths =
    {
        new(@"VideoPlayer cannot play url : (?<p>.+)$"),
        new(@"Can't play movie \[(?<p>.*)\]"),
        new(@"while reading (?<p>.+)$")
    };

    private float _currentUrlAssignedAt = float.NegativeInfinity;
    private float _previousUrlAssignedAt = float.NegativeInfinity;
    private event Action<string, string?, bool>? VideoPlayerErrorReceivedEvent;

    public float PanStereo
    {
        set => _videoPlayerAudioSource.panStereo = value;
    }

    public float PlaybackSpeed
    {
        get => _player.playbackSpeed;
        set => _player.playbackSpeed = value;
    }

    public bool PlayerIsPrepared => _player.isPrepared;

    public double PlayerLength => _player.length;

    public double PlayerTime
    {
        get => _player.time;
        set => _player.time = value;
    }

    public float VideoDuration => (float)_player.length;

    public Color ScreenColor
    {
        // sharedMaterial: reading .material can make a hidden copy.
        get => _screenRenderer.sharedMaterial.color;
        set => _screenRenderer.sharedMaterial.color = value;
    }

    public bool VideoEnded { get; private set; }

    public float Volume
    {
        set => _videoPlayerAudioSource.volume = value;
    }

    public string Url
    {
        get => _player.url;
        set
        {
            if (!string.Equals(_player.url, value, StringComparison.Ordinal))
            {
                _previousUrlAssignedAt = _currentUrlAssignedAt;
                _currentUrlAssignedAt = Time.realtimeSinceStartup;
            }

            // Always assign, even the same path: Unity only re-prepares (and raises prepareCompleted) after a url
            // assignment. Skipping it left a map sharing the already-loaded file with a blank screen.
            _player.url = value;
        }
    }

    public bool IsPlaying => _player.isPlaying;
    public bool IsFading => _easingHandler.IsFading;
    // A Play() is waiting for its first frame
    public bool IsStarting => _firstFrameStopwatch.IsRunning;
    // The white test texture is on the screen (a playing video replaces it in Update)
    public bool IsShowingTestTexture => _showingTestTexture;
    public bool IsPrepared => _player.isPrepared;
    [NonSerialized] public bool IsSyncing;

    internal void Startup(VideoPlayer.FrameReadyEventHandler frameReadyEventHandler,
        VideoPlayer.EventHandler preparedCompleteEventHandler, Action<string, string?, bool>? videoPlayerErrorReceivedEvent)
    {
        _screenManager = new ScreenManager(_config, _curvedSurfaceFactory, _customBloomPrePassFactory, _loggingService);
        CreateScreen();
        _screenRenderer = _screenManager.GetRenderer();
        _screenMaterial = new Material(GetShader().Result) { color = _screenColorOff, enableInstancing = true };
        _screenRenderer.sharedMaterial = _screenMaterial;

        _player = gameObject.AddComponent<VideoPlayer>();
        _player.source = VideoSource.Url;
        _player.renderMode = VideoRenderMode.RenderTexture;
        _renderTexture = _screenManager.CreateRenderTexture();
        _renderTexture.wrapMode = TextureWrapMode.Mirror;
        _player.targetTexture = _renderTexture;

        _player.playOnAwake = false;
        _player.waitForFirstFrame = true;
        _player.errorReceived += VideoPlayerErrorReceived;
        _player.prepareCompleted += VideoPlayerPrepareComplete;
        _player.started += VideoPlayerStarted;
        _player.loopPointReached += VideoPlayerFinished;

        // TODO: PanStereo does not work as expected with this AudioSource. Panning fully to one side is still slightly audible in the other.
        _videoPlayerAudioSource = gameObject.AddComponent<AudioSource>();
        _player.audioOutputMode = VideoAudioOutputMode.AudioSource;
        _player.SetTargetAudioSource(0, _videoPlayerAudioSource);
        Mute();
        _screenManager.SetScreensActive(false);
        LoopVideo(false);

        _videoPlayerAudioSource.reverbZoneMix = 0f;
        _videoPlayerAudioSource.playOnAwake = false;
        _videoPlayerAudioSource.spatialize = false;

        _screenManager.EnableColorBlending(true);
        _easingHandler.EasingUpdate += FadeHandlerUpdate;
        Hide();

        BSEvents.menuSceneLoaded += OnMenuSceneLoaded;
        SetDefaultMenuPlacement();

        AddFrameReadyEventHandler(frameReadyEventHandler);
        _player.sendFrameReadyEvents = true;
        _player.prepareCompleted += preparedCompleteEventHandler;
        VideoPlayerErrorReceivedEvent += videoPlayerErrorReceivedEvent;
    }

    public void Shutdown(VideoPlayer.FrameReadyEventHandler frameReadyEventHandler,
        VideoPlayer.EventHandler preparedCompleteEventHandler, Action<string, string?, bool>? videoPlayerErrorReceivedEvent)
    {
        RemoveFrameReadyEventHandler(frameReadyEventHandler);
        _player.prepareCompleted -= preparedCompleteEventHandler;
        VideoPlayerErrorReceivedEvent -= videoPlayerErrorReceivedEvent;
    }

    #region Event Handler Binding

    public void AddEasingUpdateEventHandler(Action<float>? eventHandler)
    {
        _easingHandler.EasingUpdate += eventHandler;
    }

    public void RemoveEasingUpdateEventHandler(Action<float>? eventHandler)
    {
        _easingHandler.EasingUpdate -= eventHandler;
    }

    public void AddFrameReadyEventHandler(VideoPlayer.FrameReadyEventHandler eventHandler)
    {
        _player.frameReady += eventHandler;
    }

    public void RemoveFrameReadyEventHandler(VideoPlayer.FrameReadyEventHandler eventHandler)
    {
        _player.frameReady -= eventHandler;
    }

    public void AddPrepareCompletedEventHandler(VideoPlayer.EventHandler eventHandler)
    {
        _player.prepareCompleted += eventHandler;
    }

    #endregion

    public void RemovePrepareCompletedEventHandler(VideoPlayer.EventHandler handler)
    {
        _player.prepareCompleted -= handler;
    }

    public void SetVolumeScale(float volume)
    {
        _volumeScale = volume;
    }

    public void UnloadVideo()
    {
        // Nothing is starting once the video is unloaded; a running first-frame timer would block the next Play()
        _player.frameReady -= FirstFrameReady;
        _firstFrameStopwatch.Reset();
        Url = null!;
        _player.Prepare();
    }

    #region Unity Event Functions

    public void OnDestroy()
    {
        BSEvents.lateMenuSceneLoadedFresh -= CreateScreenAndPlayer;
        BSEvents.menuSceneLoaded -= OnMenuSceneLoaded;
        _easingHandler.EasingUpdate -= FadeHandlerUpdate;
        if (_renderTexture != null)
        {
            _renderTexture.Release();
            Destroy(_renderTexture);
        }

        if (_screenMaterial != null) Destroy(_screenMaterial);
        _screenMaterial = null;
    }

    #endregion

    private void CreateScreenAndPlayer(ScenesTransitionSetupDataSO? scenesTransition)
    {
    }

    private void CreateScreen()
    {
        _screenManager.CreateScreen(transform);
        _screenManager.SetScreensActive(true);
        SetDefaultMenuPlacement();
    }

    internal GameObject CreateScreen(Transform parent)
    {
        var newScreen = _screenManager.CreateScreen(parent);
        _screenManager.SetScreensActive(true);
        SetDefaultMenuPlacement();
        return newScreen;
    }

    private static async Task<Shader> GetShader(string? path = null)
    {
        AssetBundle myLoadedAssetBundle;
        if (path == null)
        {
            var bundle = await BeatSaberMarkupLanguage.Utilities.GetResourceAsync(Assembly.GetExecutingAssembly(),
                "BeatSaberTheater.Resources.bstheater.bundle");
            if (bundle == null || bundle.Length == 0)
            {
                Plugin._log.Error("GetResource failed");
                return Shader.Find("Hidden/BlitAdd");
            }

            myLoadedAssetBundle = AssetBundle.LoadFromMemory(bundle);
            if (myLoadedAssetBundle == null)
            {
                Plugin._log.Error("LoadFromMemory failed");
                return Shader.Find("Hidden/BlitAdd");
            }
        }
        else
        {
            myLoadedAssetBundle = AssetBundle.LoadFromFile(path);
        }

        var shader = myLoadedAssetBundle.LoadAsset<Shader>("VideoShader");
        myLoadedAssetBundle.Unload(false);

        return shader;
    }

    public void FadeHandlerUpdate(float value)
    {
        ScreenColor = ScreenColorOn * value;
        if (!_muted) Volume = MAX_VOLUME * _volumeScale * value;

        if (value >= 1 && _bodyVisible)
            _screenManager.SetScreenBodiesActive(true);
        else
            _screenManager.SetScreenBodiesActive(false);

        if (value == 0 && _player.url == _currentlyPlayingVideo && _waitingForFadeOut) Stop();
    }

    public void OnMenuSceneLoaded()
    {
        SetDefaultMenuPlacement();
    }

    public void SetDefaultMenuPlacement(float? width = null)
    {
        var placement = Placement.MenuPlacement;
        placement.Width = width ?? placement.Height * (21f / 9f);
        SetPlacement(placement);
    }

    public void SetPlacement(Placement placement)
    {
        _screenManager.SetPlacement(placement);
    }

    private void FirstFrameReady(VideoPlayer player, long frame)
    {
        //This is done because the video screen material needs to be set to white, otherwise no video would be visible.
        //When no video is playing, we want it to be black though to not blind the user.
        //If we set the white color when calling Play(), a few frames of white screen are still visible.
        //So, we wait before the player renders its first frame and then set the color, making the switch invisible.
        FadeIn();
        _firstFrameStopwatch.Stop();
        _loggingService.Debug("Delay from Play() to first frame: " + _firstFrameStopwatch.ElapsedMilliseconds + " ms");
        _firstFrameStopwatch.Reset();
        _screenManager.SetAspectRatio(GetVideoAspectRatio());
        _player.frameReady -= FirstFrameReady;
    }

    // Shows the paused player's current frame, as FirstFrameReady does for a started one: the trim view's still frames.
    public void ShowCurrentFrame()
    {
        FadeIn();
        _screenManager.SetAspectRatio(GetVideoAspectRatio());
    }

    // Re-applies the brightness setting at the current fade value, e.g. while a slider is being dragged
    public void RefreshBrightness()
    {
        if (_screenRenderer == null) return;
        ScreenColor = ScreenColorOn * _easingHandler.Value;
    }

    public void SetLimiterGain(float gain)
    {
        gain = Mathf.Clamp01(gain);
        if (gain == _limiterGain) return;

        _limiterGain = gain;
        RefreshBrightness();
    }

    public void SetBrightness(float brightness)
    {
        _easingHandler.Value = brightness;
    }

    public void SetBloomIntensity(float? bloomIntensity)
    {
        _screenManager.SetBloomIntensity(bloomIntensity);
    }

    internal void LoopVideo(bool loop)
    {
        _player.isLooping = loop;
    }

    public void Show()
    {
        FadeIn(0);
    }

    public void FadeIn(float duration = 0.4f)
    {
        // if (EnvironmentController.IsScreenHidden) return;

        _screenManager.SetScreensActive(true);
        _waitingForFadeOut = false;
        _easingHandler.EaseIn(duration);
    }

    public void Hide()
    {
        FadeOut(0);
    }

    // Hides the screen at once, like Hide(), but keeps the video loaded. Hide() sets _waitingForFadeOut, so the fade
    // reaching 0 calls Stop(), which unloads the player. A delayed start waiting for the song clock needs the video that
    // was loaded at scene start to stay loaded.
    public void HideKeepLoaded()
    {
        _waitingForFadeOut = false;
        // A Play() still waiting for its first frame would fade the screen back in on any frame the paused player shows
        // (for example after the seek to 0). Play() subscribes it again when the video really starts.
        _player.frameReady -= FirstFrameReady;
        _firstFrameStopwatch.Reset();
        _easingHandler.EaseOut(0);
        _screenManager.SetScreensActive(false);
        Shader.SetGlobalInt(TheaterStatusProperty, 0);
        stopped?.Invoke();
    }

    public void FadeOut(float duration = 0.7f)
    {
        _waitingForFadeOut = true;
        _easingHandler.EaseOut(duration);
    }

    public void ShowScreenBody()
    {
        _bodyVisible = true;
        if (!_easingHandler.IsFading && _easingHandler.IsOne) _screenManager.SetScreenBodiesActive(true);
    }

    public void HideScreenBody()
    {
        _bodyVisible = false;
        if (!_easingHandler.IsFading) _screenManager.SetScreenBodiesActive(false);
    }

    public void Play()
    {
        if (_firstFrameStopwatch.IsRunning) return;

        _loggingService.Debug("Starting playback, waiting for first frame...");
        _waitingForFadeOut = false;
        _firstFrameStopwatch.Start();
        _player.frameReady -= FirstFrameReady;
        _player.frameReady += FirstFrameReady;
        _player.Play();
        Shader.SetGlobalInt(TheaterStatusProperty, 1);
    }

    public void Pause()
    {
        _player.Pause();
        _firstFrameStopwatch.Reset();
    }

    public void Stop()
    {
        _loggingService.Debug("Stopping playback");
        _player.Stop();
        stopped?.Invoke();
        SetStaticTexture(null);
        Shader.SetGlobalInt(TheaterStatusProperty, 0);
        _screenManager.SetScreensActive(false);
        _firstFrameStopwatch.Reset();
    }

    public void Prepare()
    {
        stopped?.Invoke();
        _waitingForFadeOut = false;
        // A newly loaded video hasn't ended. Without this, a video that ended in the previous attempt blocked
        // ResumeVideo after a restart, until the new attempt's video started.
        VideoEnded = false;
        _player.Prepare();
    }

    private void Update()
    {
        if (_showingTestTexture)
        {
            // A prepared, paused video still has a texture. Only live playback takes over from the white test.
            if (!_player.isPlaying) return;
            _showingTestTexture = false;
        }

        if (_player.isPlaying || (_player.isPrepared && _player.isPaused)) SetTexture(_player.texture);
    }

    // For manual invocation instead of the event function
    public void UpdateScreenContent()
    {
        SetTexture(_player.texture);
    }

    private void SetTexture(Texture? texture)
    {
        Shader.SetGlobalTexture(TheaterVideoTexture, texture);
    }

    public void SetCoverTexture(Texture? texture)
    {
        _showingTestTexture = false; // another image takes the screen, so the white test no longer owns it
        SetTexture(texture);

        if (texture == null) return;

        var placement = Placement.CoverPlacement;
        var width = (float)texture.width / texture.height * placement.Height;
        placement.Width = width;
        SetPlacement(placement);
        FadeIn();
    }

    public void SetStaticTexture(Texture? texture)
    {
        if (texture == null)
        {
            ClearTexture();
            return;
        }

        _showingTestTexture = false; // another image takes the screen, so the white test no longer owns it
        SetTexture(texture);
        var width = (float)texture.width / texture.height * Placement.MenuPlacement.Height;
        SetDefaultMenuPlacement(width);
        _screenManager.SetShaderParameters(null);
    }

    public void ShowTestTexture(Texture texture)
    {
        _showingTestTexture = true;
        SetTexture(texture);
        SetDefaultMenuPlacement();
        _screenManager.SetShaderParameters(null);
        FadeIn(0.2f);
    }

    public void ClearTexture()
    {
        _showingTestTexture = false;
        var rt = RenderTexture.active;
        RenderTexture.active = _renderTexture;
        GL.Clear(true, true, Color.black);
        RenderTexture.active = rt;
        SetTexture(_renderTexture);
    }

    private static void VideoPlayerPrepareComplete(VideoPlayer source)
    {
        Plugin._log.Debug("Video player prepare complete");
        var texture = source.texture;
        Plugin._log.Debug($"Video resolution: {texture.width}x{texture.height}");
    }

    private void VideoPlayerStarted(VideoPlayer source)
    {
        _loggingService.Debug("Video player started event");
        _currentlyPlayingVideo = source.url;
        _waitingForFadeOut = false;
        VideoEnded = false;
    }

    private void VideoPlayerFinished(VideoPlayer source)
    {
        _loggingService.Debug("Video player loop point event");
        if (!_player.isLooping)
        {
            VideoEnded = true;
            SetBrightness(0f);
        }
    }

    private void VideoPlayerErrorReceived(VideoPlayer source, string message)
    {
        if (message == "Can't play movie []")
            //Expected when preparing null source
            return;

        _loggingService.Error("Video player error: " + message);
        string? path = null;
        foreach (var pattern in ErrorPaths)
        {
            var match = pattern.Match(message);
            if (!match.Success) continue;
            path = match.Groups["p"].Value;
            break;
        }

        var ambiguous = path == null && Time.realtimeSinceStartup - _currentUrlAssignedAt < 2f &&
                        _currentUrlAssignedAt - _previousUrlAssignedAt < 2f;
        VideoPlayerErrorReceivedEvent?.Invoke(message, path, ambiguous);
    }

    public float GetVideoAspectRatio()
    {
        var texture = _player.texture;
        if (texture != null && texture.width != 0 && texture.height != 0)
        {
            var aspectRatio = (float)texture.width / texture.height;
            return aspectRatio;
        }

        _loggingService.Debug("Using default aspect ratio (texture missing)");
        return 16f / 9f;
    }

    public void Mute()
    {
        _muted = true;
        Volume = 0f;
    }

    public void Unmute()
    {
        _muted = false;
    }

    public void SetSoftParent(Transform? parent)
    {
        if (_config.Enable360Rotation) _screenManager.SetSoftParent(parent);
    }

    public GameObject? GetFirstScreen()
    {
        return _screenManager?.ScreenGroups[0].Screen;
    }

    public GameObject? FindScreen(Predicate<ScreenObjectGroup> predicate)
    {
        return _screenManager?.ScreenGroups.Find(predicate)?.Screen;
    }

    public void AddScreen(GameObject screen, CurvedSurface curvedSurface, CustomBloomPrePass customBloomPrePass)
    {
        _screenManager.ScreenGroups.Add(new ScreenObjectGroup(screen, curvedSurface, customBloomPrePass));
    }

    public void SetScreenShaderParameters(VideoConfig? config)
    {
        _screenManager.SetShaderParameters(config);
    }

    public void ScreenMenuLoadedFresh()
    {
        _screenManager.OnGameSceneLoadedFresh();
    }

    public void DisableScreen()
    {
        _screenManager.SetScreensActive(false);
    }

    public void ResetScreens()
    {
        _screenManager.ResetScreens();
    }
}
