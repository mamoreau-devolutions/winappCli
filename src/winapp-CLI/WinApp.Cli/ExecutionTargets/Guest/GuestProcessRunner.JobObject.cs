// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;
using Windows.Win32.System.JobObjects;

namespace WinApp.Cli.ExecutionTargets.Guest;

/// <summary>
/// A single Win32 Job Object scoped to one <see cref="GuestProcessExecution"/>. Configured with
/// <c>JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE</c> so that disposing the job — whether explicitly, via a
/// forced cancellation, or as a safety net if the owning execution is torn down unexpectedly —
/// always terminates the process and every descendant it spawned while still running.
/// </summary>
internal sealed class GuestProcessJob : IDisposable
{
    private readonly SafeFileHandle handle;
    private int disposed;

    private GuestProcessJob(SafeFileHandle handle)
    {
        this.handle = handle;
    }

    /// <summary>
    /// Creates a new, unnamed job object with <c>JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE</c> set.
    /// </summary>
    public static GuestProcessJob CreateWithKillOnJobClose()
    {
        var handle = PInvoke.CreateJobObject(lpJobAttributes: null, lpName: null);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        try
        {
            var limits = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
            {
                BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION
                {
                    LimitFlags = JOB_OBJECT_LIMIT.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE,
                },
            };

            // The ReadOnlySpan<byte>-based friendly overload keeps this call safe (no raw pointer
            // needed) while remaining a single blittable-struct write, matching
            // DisableRuntimeMarshalling's requirement that P/Invoke arguments need no COM/marshalling
            // support.
            Span<JOBOBJECT_EXTENDED_LIMIT_INFORMATION> limitsSpan = [limits];
            if (!PInvoke.SetInformationJobObject(
                handle,
                JOBOBJECTINFOCLASS.JobObjectExtendedLimitInformation,
                MemoryMarshal.AsBytes(limitsSpan)))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }

            return new GuestProcessJob(handle);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Assigns <paramref name="processHandle"/> to this job. Must be called as soon as possible
    /// after the process is created to minimize the window in which a fast-spawning descendant
    /// could be created (and escape containment) before the job takes effect.
    /// </summary>
    public void Assign(SafeHandle processHandle)
    {
        ArgumentNullException.ThrowIfNull(processHandle);
        if (!PInvoke.AssignProcessToJobObject(handle, processHandle))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
    }

    /// <summary>
    /// Forcibly terminates every process currently in the job, reporting
    /// <paramref name="exitCode"/> as their exit code. Best-effort: the job may already be empty
    /// (the process exited on its own), in which case this is a no-op.
    /// </summary>
    public void Terminate(uint exitCode) => PInvoke.TerminateJobObject(handle, exitCode);

    /// <summary>
    /// Closes the job handle. Because the job was created with
    /// <c>JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE</c>, closing the last handle to it (this one) also
    /// terminates any process still assigned to it — a safety net against leaked descendants.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        handle.Dispose();
    }
}
