using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using BeatSaberTheater.Util;
using Microsoft.Win32.SafeHandles;

namespace BeatSaberTheater.Library;

/// <summary>Owns the Windows job and all Process instances. Called only by the download worker.</summary>
internal sealed class JobProcessGroup : IDisposable
{
    private const int ExtendedLimitInformation = 9;
    private const uint KillOnJobClose = 0x2000;
    private readonly LoggingService _log;
    private readonly List<Process> _started = new();
    private readonly List<Process> _unassigned = new();
    private SafeFileHandle? _job;

    public JobProcessGroup(LoggingService log)
    {
        _log = log;
        _job = CreateGroup();
    }

    private SafeFileHandle? CreateGroup()
    {
        var handle = CreateJobObject(IntPtr.Zero, null);
        if (!handle.IsInvalid)
        {
            var limits = new ExtendedLimits { BasicLimitInformation = new BasicLimits { LimitFlags = KillOnJobClose } };
            if (SetInformationJobObject(handle, ExtendedLimitInformation, ref limits, (uint)Marshal.SizeOf<ExtendedLimits>()))
                return handle;
        }

        var error = new Win32Exception(Marshal.GetLastWin32Error());
        handle.Dispose();
        _log.Warn($"Could not initialize a download Job Object; cancellation will use taskkill: {error.Message}");
        return null;
    }

    public void Start(Process process)
    {
        try
        {
            if (!process.Start()) throw new InvalidOperationException("Could not start a video download process.");
        }
        catch
        {
            process.Dispose();
            throw;
        }

        _started.Add(process);
        if (_job != null && AssignProcessToJobObject(_job, process.Handle)) return;
        _unassigned.Add(process);
        if (_job != null)
            _log.Warn($"Could not assign download process {process.Id} to the Job Object: " +
                      new Win32Exception(Marshal.GetLastWin32Error()).Message);
    }

    public void Terminate()
    {
        if (_job != null && !TerminateJobObject(_job, 1))
        {
            _log.Warn($"Could not terminate download Job Object: {new Win32Exception(Marshal.GetLastWin32Error()).Message}");
            // The handle has kill-on-close enabled even if an explicit termination fails.
            _job.Dispose();
            _job = null;
        }

        foreach (var process in _unassigned)
        {
            try
            {
                if (process.HasExited) continue;
                using var killer = Process.Start(new ProcessStartInfo
                {
                    FileName = "taskkill.exe",
                    Arguments = $"/PID {process.Id} /T /F",
                    UseShellExecute = false,
                    CreateNoWindow = true
                });
                killer?.WaitForExit();
                if (!process.HasExited) process.Kill();
            }
            catch (Exception e)
            {
                _log.Warn(e);
                try { if (!process.HasExited) process.Kill(); }
                catch (Exception killError) { _log.Warn(killError); }
            }
        }
    }

    public void ReopenAfterProbeTimeout()
    {
        _job?.Dispose();
        _job = CreateGroup();
    }

    public void Dispose()
    {
        try
        {
            if (_started.Exists(process => !process.HasExited)) Terminate();
        }
        catch (Exception e) { _log.Warn(e); }
        _job?.Dispose();

        foreach (var process in _started)
        {
            try
            {
                if (!process.WaitForExit(10000))
                    _log.Warn($"Download process {process.Id} did not exit during cleanup.");
            }
            catch (Exception e) { _log.Warn(e); }
            finally { process.Dispose(); }
        }
    }

    // Windows CRT argument quoting. Backslashes are literal except before a quote or the closing quote.
    internal static string QuoteArg(string value)
    {
        var quoted = new StringBuilder("\"");
        var backslashes = 0;
        foreach (var character in value)
        {
            if (character == '\\')
            {
                backslashes++;
                continue;
            }

            quoted.Append('\\', character == '"' ? backslashes * 2 + 1 : backslashes);
            quoted.Append(character);
            backslashes = 0;
        }

        quoted.Append('\\', backslashes * 2);
        return quoted.Append('"').ToString();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        public BasicLimits BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObject(IntPtr jobAttributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int infoClass, ref ExtendedLimits info, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, IntPtr process);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateJobObject(SafeFileHandle job, uint exitCode);
}
