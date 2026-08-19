// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using Windows.Win32;

namespace WinApp.Cli.ExecutionTargets.Guest;

/// <summary>
/// Delivers a CTRL_BREAK console control event to a guest process's console process group, used by
/// <see cref="GuestProcessExecution"/> as the first, graceful step of cancellation before falling
/// back to a forceful <see cref="GuestProcessJob.Terminate"/>.
/// </summary>
internal static class GuestProcessCtrlBreak
{
    /// <summary>
    /// Attempts to deliver CTRL_BREAK to the console process group rooted at
    /// <paramref name="processGroupId"/> (the PID of a process started with
    /// <see cref="System.Diagnostics.ProcessStartInfo.CreateNewProcessGroup"/> set, whose own PID
    /// doubles as its process group ID). Returns <see langword="false"/> — rather than throwing —
    /// when delivery isn't possible (for example, no console is attached), so callers can fall back
    /// straight to a forceful kill instead of treating that as a hard failure.
    /// </summary>
    public static bool TrySend(int processGroupId)
    {
        try
        {
            return PInvoke.GenerateConsoleCtrlEvent(PInvoke.CTRL_BREAK_EVENT, unchecked((uint)processGroupId));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
    }
}
