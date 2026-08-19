// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Globalization;
using WinApp.Cli.ExecutionTargets.Guest;
using WinApp.Cli.ExecutionTargets.WindowsSandbox.Guest;

namespace WinApp.Cli.ExecutionTargets.WindowsSandbox;

internal sealed class WindowsSandboxBackend(
    IWindowsSandboxHost host,
    IWindowsSandboxCli cli,
    IWindowsSandboxStateStore stateStore,
    IWindowsSandboxMutationLock mutationLock,
    IWindowsSandboxGuestConnectionFactory guestConnectionFactory) : IExecutionTargetBackend
{
    private static readonly ExecutionTargetCapabilities RunningCapabilities =
        new(true, false, false, false, false, false);
    private static readonly ExecutionTargetCapabilities ConnectedCapabilities =
        new(true, true, true, false, false, false);

    public ExecutionTargetRef Target => ExecutionTargetRef.WindowsSandboxDefault;

    public async Task<ExecutionTargetProbeResult> ProbeAsync(
        CancellationToken cancellationToken = default)
    {
        if (!host.IsSupportedOperatingSystem)
        {
            return new ExecutionTargetProbeResult(false, [UnsupportedHost()]);
        }

        var list = await cli.ListAsync(cancellationToken);
        if (!list.Succeeded)
        {
            return new ExecutionTargetProbeResult(false, [CliDiagnostic(list)]);
        }

        return ExecutionTargetProbeResult.Supported;
    }

    public async Task<ExecutionTargetStatusResult> GetStatusAsync(
        CancellationToken cancellationToken = default)
    {
        if (!host.IsSupportedOperatingSystem)
        {
            return UnavailableStatus(UnsupportedHost());
        }

        var list = await cli.ListAsync(cancellationToken);
        if (!list.Succeeded)
        {
            return UnavailableStatus(CliDiagnostic(list));
        }

        var state = await stateStore.ReadAsync(cancellationToken);
        return ReconcileStatus(list.Value!, state);
    }

    public Task<ExecutionTargetEnsureResult> EnsureAsync(
        ExecutionTargetRequirements requirements,
        CancellationToken cancellationToken = default)
    {
        if (requirements.InteractiveDesktop && !requirements.GuestExecution)
        {
            return Task.FromResult(ExecutionTargetEnsureResult.Failure(new ExecutionTargetDiagnostic(
                ExecutionTargetDiagnosticCode.CapabilityUnavailable,
                "The Windows Sandbox foundation does not establish an interactive guest session.")));
        }

        return Task.Run(() => EnsureUnderLock(requirements, cancellationToken), cancellationToken);
    }

    private ExecutionTargetEnsureResult EnsureUnderLock(
        ExecutionTargetRequirements requirements,
        CancellationToken cancellationToken)
    {
        using var lease = mutationLock.Acquire(cancellationToken);

        if (!host.IsSupportedOperatingSystem)
        {
            return ExecutionTargetEnsureResult.Failure(UnsupportedHost());
        }

        var list = cli.ListAsync(cancellationToken).GetAwaiter().GetResult();
        if (!list.Succeeded)
        {
            return ExecutionTargetEnsureResult.Failure(CliDiagnostic(list));
        }

        var stateRead = stateStore.ReadAsync(cancellationToken).GetAwaiter().GetResult();
        var runningIds = list.Value!;
        if (runningIds.Count > 0)
        {
            return EnsureExisting(runningIds, stateRead, requirements, cancellationToken);
        }

        if (stateRead.Status is WindowsSandboxStateReadStatus.Corrupt
            or WindowsSandboxStateReadStatus.UnsupportedVersion
            or WindowsSandboxStateReadStatus.UnsafePath)
        {
            return ExecutionTargetEnsureResult.Failure(StateDiagnostic(stateRead));
        }

        var previousRevision = stateRead.State?.Revision ?? 0;
        if (previousRevision == long.MaxValue)
        {
            return ExecutionTargetEnsureResult.Failure(new ExecutionTargetDiagnostic(
                ExecutionTargetDiagnosticCode.WindowsSandboxStateUnavailable,
                "Windows Sandbox ownership state revision cannot be advanced safely."));
        }
        var nextRevision = previousRevision + 1;

        // Without a returned ID, a post-cancellation singleton cannot be distinguished
        // from an externally started Sandbox and must not be stopped automatically.
        var start = cli.StartAsync(cancellationToken).GetAwaiter().GetResult();
        if (!start.Succeeded)
        {
            return ExecutionTargetEnsureResult.Failure(StartDiagnostic(start));
        }

        var startedId = start.Value!;
        try
        {
            var confirmation = cli.ListAsync(cancellationToken).GetAwaiter().GetResult();
            if (!confirmation.Succeeded ||
                confirmation.Value!.Count != 1 ||
                !string.Equals(confirmation.Value[0], startedId, StringComparison.OrdinalIgnoreCase))
            {
                var detail = confirmation.Succeeded
                    ? "The newly started Windows Sandbox could not be confirmed as the only running instance."
                    : confirmation.Error!;
                return FailureWithRollback(new ExecutionTargetDiagnostic(
                    ExecutionTargetDiagnosticCode.WindowsSandboxStartFailed,
                    detail,
                    RecoveryCommand(startedId)),
                    startedId);
            }

            var epoch = ExecutionTargetEpoch.Create();
            var state = new WindowsSandboxTargetState
            {
                Schema = WindowsSandboxTargetState.CurrentSchema,
                TargetId = ExecutionTargetRef.WindowsSandboxDefaultId,
                ProviderInstanceId = startedId,
                Epoch = epoch.Value,
                Revision = nextRevision,
                CreatedAtUtc = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            };
            IGuestConnection? connection = null;
            if (requirements.GuestExecution)
            {
                var connected = guestConnectionFactory.EnsureConnectedAsync(
                    startedId,
                    epoch,
                    existingBinding: null,
                    cancellationToken).GetAwaiter().GetResult();
                if (!connected.Succeeded)
                {
                    return FailureWithRollback(GuestDiagnostic(connected), startedId);
                }
                connection = connected.Connection;
                state.Agent = connected.Binding;
            }

            try
            {
                stateStore.WriteAsync(state, cancellationToken).GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                DisposeConnection(connection);
                return FailureWithRollback(new ExecutionTargetDiagnostic(
                    ExecutionTargetDiagnosticCode.WindowsSandboxStateUnavailable,
                    $"Failed to commit Windows Sandbox ownership state: {ex.Message}",
                    RecoveryCommand(startedId)),
                    startedId);
            }

            return Success(startedId, epoch, connection);
        }
        catch (OperationCanceledException)
        {
            _ = Rollback(startedId);
            throw;
        }
    }

    private ExecutionTargetEnsureResult EnsureExisting(
        IReadOnlyList<string> runningIds,
        WindowsSandboxStateReadResult stateRead,
        ExecutionTargetRequirements requirements,
        CancellationToken cancellationToken)
    {
        if (stateRead.Status is WindowsSandboxStateReadStatus.Corrupt
            or WindowsSandboxStateReadStatus.UnsupportedVersion
            or WindowsSandboxStateReadStatus.UnsafePath)
        {
            return ExecutionTargetEnsureResult.Failure(StateDiagnostic(stateRead));
        }

        if (runningIds.Count == 1 &&
            stateRead.Status == WindowsSandboxStateReadStatus.Valid &&
            string.Equals(
                runningIds[0],
                stateRead.State!.ProviderInstanceId,
                StringComparison.OrdinalIgnoreCase))
        {
            var epoch = new ExecutionTargetEpoch(stateRead.State.Epoch);
            if (!requirements.GuestExecution)
            {
                return Success(runningIds[0], epoch, null);
            }

            var connected = guestConnectionFactory.EnsureConnectedAsync(
                runningIds[0],
                epoch,
                stateRead.State.Agent,
                cancellationToken).GetAwaiter().GetResult();
            if (!connected.Succeeded)
            {
                return ExecutionTargetEnsureResult.Failure(GuestDiagnostic(connected));
            }
            if (connected.BindingChanged)
            {
                if (stateRead.State.Revision == long.MaxValue)
                {
                    DisposeConnection(connected.Connection);
                    return ExecutionTargetEnsureResult.Failure(new ExecutionTargetDiagnostic(
                        ExecutionTargetDiagnosticCode.WindowsSandboxStateUnavailable,
                        "Windows Sandbox ownership state revision cannot be advanced safely."));
                }

                stateRead.State.Schema = WindowsSandboxTargetState.CurrentSchema;
                stateRead.State.Agent = connected.Binding;
                stateRead.State.Revision = checked(stateRead.State.Revision + 1);
                try
                {
                    stateStore.WriteAsync(stateRead.State, cancellationToken).GetAwaiter().GetResult();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    DisposeConnection(connected.Connection);
                    return ExecutionTargetEnsureResult.Failure(new ExecutionTargetDiagnostic(
                        ExecutionTargetDiagnosticCode.WindowsSandboxStateUnavailable,
                        $"Failed to commit Windows Sandbox guest binding state: {ex.Message}"));
                }
            }

            return Success(runningIds[0], epoch, connected.Connection);
        }

        return ExecutionTargetEnsureResult.Failure(UnmanagedDiagnostic(runningIds));
    }

    private ExecutionTargetStatusResult ReconcileStatus(
        IReadOnlyList<string> runningIds,
        WindowsSandboxStateReadResult stateRead)
    {
        if (runningIds.Count == 0)
        {
            if (stateRead.Status is WindowsSandboxStateReadStatus.Corrupt
                or WindowsSandboxStateReadStatus.UnsupportedVersion
                or WindowsSandboxStateReadStatus.UnsafePath)
            {
                return UnavailableStatus(StateDiagnostic(stateRead));
            }

            return new ExecutionTargetStatusResult(
                Target,
                ExecutionTargetStatus.Stopped,
                null,
                null,
                ExecutionTargetCapabilities.Stopped,
                []);
        }

        if (stateRead.Status is WindowsSandboxStateReadStatus.Corrupt
            or WindowsSandboxStateReadStatus.UnsupportedVersion
            or WindowsSandboxStateReadStatus.UnsafePath)
        {
            return UnavailableStatus(StateDiagnostic(stateRead));
        }

        if (runningIds.Count == 1 &&
            stateRead.Status == WindowsSandboxStateReadStatus.Valid &&
            string.Equals(
                runningIds[0],
                stateRead.State!.ProviderInstanceId,
                StringComparison.OrdinalIgnoreCase))
        {
            return new ExecutionTargetStatusResult(
                Target,
                ExecutionTargetStatus.Running,
                runningIds[0],
                new ExecutionTargetEpoch(stateRead.State.Epoch),
                RunningCapabilities,
                []);
        }

        var diagnostic = UnmanagedDiagnostic(runningIds);
        return new ExecutionTargetStatusResult(
            Target,
            ExecutionTargetStatus.Unmanaged,
            null,
            null,
            ExecutionTargetCapabilities.Stopped,
            [diagnostic]);
    }

    private ExecutionTargetEnsureResult FailureWithRollback(
        ExecutionTargetDiagnostic primary,
        string instanceId)
    {
        var rollbackDiagnostic = Rollback(instanceId);
        return rollbackDiagnostic is null
            ? ExecutionTargetEnsureResult.Failure(primary)
            : ExecutionTargetEnsureResult.Failure(primary, rollbackDiagnostic);
    }

    private ExecutionTargetDiagnostic? Rollback(string instanceId)
    {
        var result = cli.StopAsync(instanceId, CancellationToken.None).GetAwaiter().GetResult();
        return result.Succeeded
            ? null
            : new ExecutionTargetDiagnostic(
                ExecutionTargetDiagnosticCode.WindowsSandboxRollbackFailed,
                $"Failed to stop newly created Windows Sandbox instance {instanceId}: {result.Error}",
                RecoveryCommand(instanceId));
    }

    private ExecutionTargetEnsureResult Success(
        string instanceId,
        ExecutionTargetEpoch epoch,
        IGuestConnection? connection) =>
        new(
            new ExecutionTargetInstance(
                Target,
                instanceId,
                epoch,
                connection is null ? RunningCapabilities : ConnectedCapabilities,
                connection),
            []);

    private static ExecutionTargetDiagnostic GuestDiagnostic(WindowsSandboxGuestConnectResult result) =>
        new(
            result.FailureCode ?? ExecutionTargetDiagnosticCode.WindowsSandboxGuestTransportFailed,
            result.Error ?? "The Windows Sandbox guest connection could not be established.");

    private static void DisposeConnection(IGuestConnection? connection)
    {
        if (connection is not null)
        {
            connection.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private ExecutionTargetStatusResult UnavailableStatus(ExecutionTargetDiagnostic diagnostic) =>
        new(
            Target,
            ExecutionTargetStatus.Unavailable,
            null,
            null,
            ExecutionTargetCapabilities.Stopped,
            [diagnostic]);

    private static ExecutionTargetDiagnostic UnsupportedHost() =>
        new(
            ExecutionTargetDiagnosticCode.UnsupportedHost,
            "Windows Sandbox execution targets require Windows 11 version 24H2 (build 26100) or newer.");

    private static ExecutionTargetDiagnostic CliDiagnostic<T>(WindowsSandboxCliResult<T> result)
    {
        var code = result.Failure switch
        {
            WindowsSandboxCliFailure.ExecutableMissing =>
                ExecutionTargetDiagnosticCode.WindowsSandboxCliMissing,
            WindowsSandboxCliFailure.IncompatibleOutput =>
                ExecutionTargetDiagnosticCode.WindowsSandboxCliIncompatible,
            _ => ExecutionTargetDiagnosticCode.WindowsSandboxListFailed,
        };
        return new ExecutionTargetDiagnostic(code, result.Error!);
    }

    private static ExecutionTargetDiagnostic StateDiagnostic(WindowsSandboxStateReadResult state) =>
        new(
            ExecutionTargetDiagnosticCode.WindowsSandboxStateUnavailable,
            state.Error ?? "Windows Sandbox ownership state is unavailable.");

    private static ExecutionTargetDiagnostic StartDiagnostic(WindowsSandboxCliResult<string> result)
    {
        if (result.Failure is WindowsSandboxCliFailure.ExecutableMissing
            or WindowsSandboxCliFailure.IncompatibleOutput)
        {
            return CliDiagnostic(result);
        }

        return new ExecutionTargetDiagnostic(
            ExecutionTargetDiagnosticCode.WindowsSandboxStartFailed,
            result.Error!);
    }

    private static ExecutionTargetDiagnostic UnmanagedDiagnostic(IReadOnlyList<string> runningIds)
    {
        var ids = string.Join(", ", runningIds);
        var recovery = runningIds.Count == 1 ? RecoveryCommand(runningIds[0]) : null;
        return new ExecutionTargetDiagnostic(
            ExecutionTargetDiagnosticCode.WindowsSandboxUnmanagedInstance,
            $"Windows Sandbox instance(s) {ids} are running but are not provably owned by winapp.",
            recovery);
    }

    private static string RecoveryCommand(string instanceId) =>
        $"wsb stop --id {instanceId}";
}
