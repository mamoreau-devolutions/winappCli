// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

namespace WinApp.Cli.ExecutionTargets.Guest;

/// <summary>
/// Local, Job-Object-contained implementation of <see cref="IGuestConnection"/>. Every
/// <see cref="StartAsync"/> call runs the requested executable as a real Win32 process owned by a
/// dedicated Win32 Job Object (approved sandbox layer 2), so the guest-side agent — or any other
/// caller that already trusts the local process boundary — can drive it through the shared,
/// provider-neutral <see cref="IGuestExecution"/> contract without depending on where that
/// contract's messages ultimately came from (wire protocol, in-process call, etc.).
/// </summary>
internal sealed class GuestProcessRunner : IGuestConnection
{
    /// <inheritdoc/>
    public ValueTask<IGuestExecution> StartAsync(
        GuestExecutionRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        return ValueTask.FromResult<IGuestExecution>(GuestProcessExecution.Start(request));
    }

    /// <inheritdoc/>
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
