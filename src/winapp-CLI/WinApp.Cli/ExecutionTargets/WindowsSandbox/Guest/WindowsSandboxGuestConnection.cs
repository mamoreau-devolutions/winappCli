// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Runtime.CompilerServices;
using WinApp.Cli.ExecutionTargets.Guest;
using WinApp.Cli.Helpers;

namespace WinApp.Cli.ExecutionTargets.WindowsSandbox.Guest;

internal sealed class WindowsSandboxGuestConnection(
    WindowsSandboxExchange exchange,
    GuestProtocolReady ready,
    IPollDelay pollDelay) : IGuestConnection
{
    public async ValueTask<IGuestExecution> StartAsync(
        GuestExecutionRequest request,
        CancellationToken cancellationToken = default)
    {
        var operationId = Guid.NewGuid().ToString("N");
        var control = new GuestProtocolControl(
            ready.TargetId,
            ready.HostEpoch,
            ready.GuestBootNonce,
            operationId,
            Sequence: 1,
            ready.SelectedProtocol,
            GuestProtocolControlKind.Start,
            new GuestProtocolExecution(
                request.Executable,
                request.Arguments.ToArray(),
                request.CurrentDirectory,
                request.Environment is null
                    ? null
                    : new Dictionary<string, string>(request.Environment, StringComparer.Ordinal)),
            StandardInput: null,
            StandardInputSha256: null);
        GuestProtocolValidation.Validate(control);
        await exchange.WriteAsync(
            WindowsSandboxGuestProtocolFiles.Control(operationId, 1),
            control,
            GuestProtocolJsonContext.Default.GuestProtocolControl,
            cancellationToken);

        var execution = new WindowsSandboxGuestExecution(
            exchange,
            ready,
            operationId,
            pollDelay);
        await execution.WaitForStartedAsync(cancellationToken);
        return execution;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal sealed class WindowsSandboxGuestExecution(
    WindowsSandboxExchange exchange,
    GuestProtocolReady ready,
    string operationId,
    IPollDelay pollDelay) : IGuestExecution
{
    private const int PollMilliseconds = 25;
    private long _nextControlSequence = 2;
    private long _nextEventSequence = 1;
    private GuestProtocolResult? _result;
    private long _inputBytes;
    private long _outputBytes;

    public int ProcessId { get; private set; }

    internal async Task WaitForStartedAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var failed = await TryReadResultAsync(cancellationToken);
            if (failed is not null)
            {
                throw new IOException(
                    $"Guest process failed to start: {failed.Error ?? "the agent published a result before ProcessStarted."}");
            }

            var started = await exchange.TryReadAsync(
                WindowsSandboxGuestProtocolFiles.Event(operationId, _nextEventSequence),
                GuestProtocolJsonContext.Default.GuestProtocolEvent,
                deleteAfterRead: true,
                cancellationToken);
            if (started is not null)
            {
                ValidateIdentity(started);
                GuestProtocolValidation.Validate(started);
                if (started.Kind == GuestProtocolEventKind.Error && started.Error is not null)
                {
                    throw new IOException($"Guest process failed to start: {started.Error}");
                }
                if (started.Kind != GuestProtocolEventKind.ProcessStarted || started.ProcessId is not > 0)
                {
                    throw new InvalidDataException("The guest operation did not begin with a process-started event.");
                }
                ProcessId = started.ProcessId.Value;
                _nextEventSequence++;
                return;
            }

            await pollDelay.DelayAsync(PollMilliseconds, cancellationToken);
        }
    }

    public ValueTask WriteStandardInputAsync(
        ReadOnlyMemory<byte> chunk,
        CancellationToken cancellationToken = default)
    {
        if (Interlocked.Add(ref _inputBytes, chunk.Length) > GuestProtocolLimits.MaximumInputBytesPerOperation)
        {
            throw new InvalidOperationException("Guest stdin exceeded the per-operation quota.");
        }
        return WriteControlAsync(GuestProtocolControlKind.StandardInput, chunk.ToArray(), cancellationToken);
    }

    public ValueTask CompleteStandardInputAsync(CancellationToken cancellationToken = default) =>
        WriteControlAsync(GuestProtocolControlKind.StandardInputEof, null, cancellationToken);

    public async IAsyncEnumerable<GuestOutputEvent> ReadOutputAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        while (true)
        {
            var result = await TryReadResultAsync(cancellationToken);
            if (result is not null && _nextEventSequence >= result.Sequence)
            {
                yield break;
            }

            var @event = await WaitForEventAsync(_nextEventSequence, cancellationToken);
            if (@event.Kind is not (GuestProtocolEventKind.StandardOutput or GuestProtocolEventKind.StandardError) ||
                @event.Data is null)
            {
                if (@event.Kind == GuestProtocolEventKind.Error && @event.Error is not null)
                {
                   throw new IOException($"Guest execution failed: {@event.Error}");
                }
                throw new InvalidDataException("The guest operation published an invalid output event.");
            }
            if (Interlocked.Add(ref _outputBytes, @event.Data.Length) >
                GuestProtocolLimits.MaximumOutputBytesPerOperation)
            {
                throw new InvalidDataException("Guest output exceeded the per-operation quota.");
            }
            yield return new GuestOutputEvent(
                @event.Sequence,
                @event.Kind == GuestProtocolEventKind.StandardOutput
                    ? GuestOutputStream.StandardOutput
                    : GuestOutputStream.StandardError,
                @event.Data);
            _nextEventSequence++;
        }
    }

    public async ValueTask<GuestExecutionResult> WaitForExitAsync(
        CancellationToken cancellationToken = default)
    {
        try
        {
            while (_result is null)
            {
                _result = await TryReadResultAsync(cancellationToken);
                if (_result is null)
                {
                    await pollDelay.DelayAsync(PollMilliseconds, cancellationToken);
                }
            }
        }
        catch (OperationCanceledException)
        {
            await WriteControlAsync(GuestProtocolControlKind.Cancel, null, CancellationToken.None);
            throw;
        }

        if (_result.ProcessId != ProcessId)
        {
            throw new InvalidDataException("The guest result PID does not match the started process.");
        }
        if (_result.Error is not null || _result.ExitCode is null)
        {
            throw new IOException($"Guest execution transport failed: {_result.Error ?? "no exit code was returned."}");
        }
        return new GuestExecutionResult(_result.ProcessId, _result.ExitCode.Value);
    }

    public ValueTask DisposeAsync()
    {
        exchange.Delete(WindowsSandboxGuestProtocolFiles.Result(operationId));
        foreach (var name in exchange.Enumerate($"guest-event-{operationId}-"))
        {
            exchange.Delete(name);
        }
        foreach (var name in exchange.Enumerate($"host-control-{operationId}-"))
        {
            exchange.Delete(name);
        }
        return ValueTask.CompletedTask;
    }

    private async ValueTask WriteControlAsync(
        GuestProtocolControlKind kind,
        byte[]? standardInput,
        CancellationToken cancellationToken)
    {
        var sequence = Interlocked.Increment(ref _nextControlSequence) - 1;
        var control = new GuestProtocolControl(
            ready.TargetId,
            ready.HostEpoch,
            ready.GuestBootNonce,
            operationId,
            sequence,
            ready.SelectedProtocol,
            kind,
            Execution: null,
            StandardInput: standardInput,
            StandardInputSha256: standardInput is null
                ? null
                : GuestProtocolValidation.ComputeSha256(standardInput));
        GuestProtocolValidation.Validate(control);
        await exchange.WriteAsync(
            WindowsSandboxGuestProtocolFiles.Control(operationId, sequence),
            control,
            GuestProtocolJsonContext.Default.GuestProtocolControl,
            cancellationToken);
    }

    private async Task<GuestProtocolEvent> WaitForEventAsync(
        long sequence,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var @event = await exchange.TryReadAsync(
                WindowsSandboxGuestProtocolFiles.Event(operationId, sequence),
                GuestProtocolJsonContext.Default.GuestProtocolEvent,
                deleteAfterRead: true,
                cancellationToken);
            if (@event is not null)
            {
                ValidateIdentity(@event);
                if (@event.Sequence != sequence)
                {
                    throw new InvalidDataException("Guest output sequence is not contiguous.");
                }
                GuestProtocolValidation.Validate(@event);
                return @event;
            }
            await pollDelay.DelayAsync(PollMilliseconds, cancellationToken);
        }
    }

    private async Task<GuestProtocolResult?> TryReadResultAsync(CancellationToken cancellationToken)
    {
        var result = await exchange.TryReadAsync(
            WindowsSandboxGuestProtocolFiles.Result(operationId),
            GuestProtocolJsonContext.Default.GuestProtocolResult,
            deleteAfterRead: false,
            cancellationToken);
        if (result is not null)
        {
            ValidateIdentity(result);
            GuestProtocolValidation.Validate(result);
        }
        return result;
    }

    private void ValidateIdentity(IGuestProtocolGuestMessage message)
    {
        if (message.TargetId != ready.TargetId ||
            message.HostEpoch != ready.HostEpoch ||
            message.GuestBootNonce != ready.GuestBootNonce ||
            message.OperationId != operationId ||
            message.Protocol != ready.SelectedProtocol)
        {
            throw new InvalidDataException("Guest event was fenced by a mismatched target epoch, boot nonce, or operation ID.");
        }
    }
}
