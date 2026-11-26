using System;
using System.Diagnostics;
using System.Text;
using System.Threading.Tasks;
using BeatSaberTheater.Download;
using BeatSaberTheater.Library;
using BeatSaberTheater.Util;
using IPA.Utilities.Async;
using Newtonsoft.Json.Linq;

namespace BeatSaberTheater.Services;

internal sealed class SearchService : YoutubeDLServiceBase
{
    private sealed class SearchRun
    {
        public volatile bool Cancelled;
    }

    private SearchRun? _active;

    public event Action<YTResult>? SearchProgress;
    public event Action? SearchFinished;

    public SearchService(PluginConfig config, LoggingService loggingService, YtDlpUpdateService ytDlpUpdateService)
        : base(loggingService, ytDlpUpdateService, config)
    {
    }

    public void Search(string query)
    {
        StopSearch();
        var run = new SearchRun();
        _active = run;
        var seconds = _config.SearchTimeoutSeconds;
        _ = Task.Run(() => RunSearch(run, query, TimeSpan.FromSeconds(seconds)));
    }

    private void RunSearch(SearchRun run, string query, TimeSpan timeout)
    {
        try
        {
            if (run.Cancelled) return;
            var arguments = JobProcessGroup.QuoteArg($"ytsearch20:{query}") + " -j -i --encoding utf-8";
            var errors = new StringBuilder();
            using var process = CreateProcess(arguments);
            using var group = new JobProcessGroup(_loggingService);
            process.StartInfo.StandardOutputEncoding = Encoding.UTF8;
            process.StartInfo.StandardErrorEncoding = Encoding.UTF8;
            process.OutputDataReceived += (_, e) =>
            {
                if (e.Data is not { } line || run.Cancelled) return;
                UnityMainThreadTaskScheduler.Factory.StartNew(() =>
                {
                    if (ReferenceEquals(_active, run)) SearchProcessDataReceived(line);
                });
            };
            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data != null) errors.AppendLine(e.Data);
            };

            _loggingService.Info($"Starting video search for {query}");
            group.Start(process);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            var timer = Stopwatch.StartNew();
            while (!process.WaitForExit(100))
            {
                if (!run.Cancelled && timer.Elapsed < timeout) continue;
                group.Terminate();
                break;
            }

            process.WaitForExit();
            // A stopped search (Download pressed, new search, Back) is terminated with exit code 1; that isn't a failure
            if (run.Cancelled) _loggingService.Info("Search stopped");
            else _loggingService.Info($"Search process exited with exit code {process.ExitCode}");
            if (!run.Cancelled && process.ExitCode != 0 && errors.Length != 0)
                _loggingService.Error(errors.ToString());
        }
        catch (Exception e) { _loggingService.Error(e); }
        finally
        {
            UnityMainThreadTaskScheduler.Factory.StartNew(() =>
            {
                if (!ReferenceEquals(_active, run)) return;
                _active = null;
                SearchFinished?.Invoke();
            });
        }
    }

    private void SearchProcessDataReceived(string line)
    {
        var output = line.Trim();
        if (!output.StartsWith("{", StringComparison.Ordinal)) return;

        try
        {
            var result = JObject.Parse(output);
            if (result["id"] != null) SearchProgress?.Invoke(new YTResult(result));
        }
        catch (Exception e)
        {
            _loggingService.Debug($"Could not read a video search result: {e.Message}");
        }
    }

    internal void StopSearch()
    {
        if (_active is { } run) run.Cancelled = true;
        _active = null;
    }
}
