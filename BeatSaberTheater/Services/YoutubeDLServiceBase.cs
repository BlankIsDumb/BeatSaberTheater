using System;
using System.Diagnostics;
using System.IO;
using BeatSaberTheater.Library;
using BeatSaberTheater.Util;
using IPA.Utilities;
using Zenject;

namespace BeatSaberTheater.Services;

internal abstract class YoutubeDLServiceBase : IInitializable
{
    private readonly string _ffmpegFilepath = Path.Combine(TheaterFileHelpers.TheaterLibsPath, "ffmpeg.exe");
    protected readonly PluginConfig _config;

    private bool _librariesAvailable;

    protected readonly LoggingService _loggingService;
    protected readonly YtDlpUpdateService _ytDlpUpdateService;

    public YoutubeDLServiceBase(LoggingService loggingService, YtDlpUpdateService ytDlpUpdateService, PluginConfig pluginConfig)
    {
        _loggingService = loggingService;
        _ytDlpUpdateService = ytDlpUpdateService;
        _config = pluginConfig;
    }

    public bool LibrariesAvailable()
    {
        if (_librariesAvailable) return true;

        // Only true is cached: on a first launch yt-dlp arrives after this container starts.
        _librariesAvailable = File.Exists(_ytDlpUpdateService.YtDlpPath) && File.Exists(_ffmpegFilepath);
        return _librariesAvailable;
    }

    private static string GetConfigFileArgument(bool autoConfig)
    {
        if (autoConfig)
        {
            return string.Empty; // Let yt-dlp find its own config files
        }

        // Check for config files in UserData and Lib paths
        var userDataConfigPath = Path.Combine(UnityGame.UserDataPath, "yt-dlp.conf");
        var libConfigPath = Path.Combine(TheaterFileHelpers.TheaterLibsPath, "yt-dlp.conf");

        if (File.Exists(userDataConfigPath))
        {
            return $" --config-location {JobProcessGroup.QuoteArg(userDataConfigPath)}";
        }

        if (File.Exists(libConfigPath))
        {
            return $" --config-location {JobProcessGroup.QuoteArg(libConfigPath)}";
        }

        // No config files found, ignore config
        return " --ignore-config";
    }

    protected Process CreateProcess(string arguments, string? workingDirectory = null)
    {
        //Use config file in UserData or Lib instead of the global yt-dlp one, or let yt-dlp auto-resolve
        arguments += GetConfigFileArgument(_config.YtDlpAutoConfig);

        var process = new Process
        {
            StartInfo =
            {
                FileName = _ytDlpUpdateService.YtDlpPath,
                Arguments = arguments,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = workingDirectory ?? string.Empty
            },
            EnableRaisingEvents = true,
            PriorityBoostEnabled = true
        };
        process.Disposed += OnProcessDisposed;

        return process;
    }

    private void OnProcessDisposed(object sender, EventArgs eventArgs)
    {
        _loggingService.Debug("Process disposed");
    }

    public virtual void Initialize()
    {
    }
}
