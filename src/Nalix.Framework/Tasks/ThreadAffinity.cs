// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nalix.Abstractions.Diagnostics;
using Nalix.Abstractions.Exceptions;

namespace Nalix.Framework.Tasks;

/// <summary>
/// Pins threads to CPU cores on Windows and Linux.
/// </summary>
internal static partial class ThreadAffinity
{
    /// <summary>
    /// Pins the current thread to the specified CPU core.
    /// Falls back gracefully if the core index is invalid or the OS is unsupported.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void PinCurrentThread(int coreIndex, string workerName)
    {
        // SetThreadAffinityMask takes one pointer-sized mask (the thread's processor group): a shift past its width
        // would wrap around and pin the thread to a low core, so a core it cannot name is skipped.
        int processorCount = System.Environment.ProcessorCount;
        int coreLimit = OperatingSystem.IsWindows() ? Math.Min(processorCount, IntPtr.Size * 8) : processorCount;
        if (coreIndex < 0 || coreIndex >= coreLimit)
        {
            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Tasks.Dispatcher))
            {
                DiagnosticsEvents.Write(DiagnosticsEvents.Tasks.Dispatcher,
                    new DiagnosticLog("FW.TaskManager:Internal", $"affinity-skip name={workerName} core={coreIndex} max={coreLimit}"));
            }
            return;
        }

        try
        {
            if (OperatingSystem.IsWindows())
            {
                nint mask = (nint)(1L << coreIndex);
                nint handle = GetCurrentThread();
                nint prev = SetThreadAffinityMask(handle, mask);

                if (prev == 0)
                {
                    int error = Marshal.GetLastPInvokeError();
                    if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Tasks.Failed))
                    {
                        DiagnosticsEvents.Write(DiagnosticsEvents.Tasks.Failed,
                            new DiagnosticLog("FW.TaskManager:Internal", $"affinity-failed name={workerName} core={coreIndex} error={error}"));
                    }
                }
                else if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Tasks.Dispatcher))
                {
                    DiagnosticsEvents.Write(DiagnosticsEvents.Tasks.Dispatcher,
                        new DiagnosticLog("FW.TaskManager:Internal", $"affinity-set name={workerName} core={coreIndex}"));
                }
            }
            else if (OperatingSystem.IsLinux())
            {
                // sched_setaffinity takes a CPU set of any length in bytes; a single 64-bit word would wrap
                // core 64 and above around to a low core.
                ulong[] mask = BuildMask(coreIndex);
                int result = sched_setaffinity(0, (nuint)(mask.Length * sizeof(ulong)), mask);

                if (result != 0)
                {
                    int error = Marshal.GetLastPInvokeError();
                    if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Tasks.Failed))
                    {
                        DiagnosticsEvents.Write(DiagnosticsEvents.Tasks.Failed,
                            new DiagnosticLog("FW.TaskManager:Internal", $"affinity-failed name={workerName} core={coreIndex} error={error}"));
                    }
                }
                else if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Tasks.Dispatcher))
                {
                    DiagnosticsEvents.Write(DiagnosticsEvents.Tasks.Dispatcher,
                        new DiagnosticLog("FW.TaskManager:Internal", $"affinity-set name={workerName} core={coreIndex}"));
                }
            }
            else
            {
                if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Tasks.Dispatcher))
                {
                    DiagnosticsEvents.Write(DiagnosticsEvents.Tasks.Dispatcher,
                        new DiagnosticLog("FW.TaskManager:Internal", $"affinity-skip-os name={workerName} os=unsupported"));
                }
            }
        }
        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
        {
            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Tasks.Failed))
            {
                DiagnosticsEvents.Write(DiagnosticsEvents.Tasks.Failed,
                    new DiagnosticLog("FW.TaskManager:Internal", $"affinity-error name={workerName} core={coreIndex}", ex));
            }
        }
    }

    /// <summary>
    /// Builds a CPU set that holds only <paramref name="coreIndex"/>: one bit per core, 64 cores per word.
    /// </summary>
    /// <param name="coreIndex">The zero-based core index; must not be negative.</param>
    /// <returns>The CPU set words, just long enough to hold the core's bit.</returns>
    internal static ulong[] BuildMask(int coreIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(coreIndex);

        ulong[] mask = new ulong[(coreIndex >> 6) + 1];
        mask[coreIndex >> 6] = 1UL << (coreIndex & 63);
        return mask;
    }

    // Windows P/Invoke
    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint SetThreadAffinityMask(nint hThread, nint dwThreadAffinityMask);

    [LibraryImport("kernel32.dll")]
    private static partial nint GetCurrentThread();

    // Linux P/Invoke
    [LibraryImport("libc", SetLastError = true)]
    private static partial int sched_setaffinity(int pid, nuint cpusetsize, [In] ulong[] mask);
}
