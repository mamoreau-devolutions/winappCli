// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using WinApp.Cli.ExecutionTargets.Guest;

namespace WinApp.Cli.ExecutionTargets.WindowsSandbox.Guest;

internal sealed record WindowsSandboxGuestConnectResult(
    IGuestConnection? Connection,
    WindowsSandboxAgentBinding? Binding,
    string? Error,
    ExecutionTargetDiagnosticCode? FailureCode,
    bool BindingChanged)
{
    public bool Succeeded => Connection is not null && Binding is not null && Error is null;
}

internal interface IWindowsSandboxGuestConnectionFactory
{
    Task<WindowsSandboxGuestConnectResult> EnsureConnectedAsync(
        string instanceId,
        ExecutionTargetEpoch epoch,
        WindowsSandboxAgentBinding? existingBinding,
        CancellationToken cancellationToken = default);
}
