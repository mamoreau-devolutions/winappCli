// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

namespace WinApp.Cli.ExecutionTargets.Guest;

/// <summary>
/// A provider-neutral connection to an execution target guest.
/// </summary>
internal interface IGuestConnection : IAsyncDisposable
{
    ValueTask<IGuestExecution> StartAsync(
        GuestExecutionRequest request,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// A single guest process. Output events are yielded in the order assigned by <see cref="GuestOutputEvent.Sequence"/>.
/// </summary>
internal interface IGuestExecution : IAsyncDisposable
{
    int ProcessId { get; }

    ValueTask WriteStandardInputAsync(
        ReadOnlyMemory<byte> chunk,
        CancellationToken cancellationToken = default);

    ValueTask CompleteStandardInputAsync(CancellationToken cancellationToken = default);

    IAsyncEnumerable<GuestOutputEvent> ReadOutputAsync(CancellationToken cancellationToken = default);

    ValueTask<GuestExecutionResult> WaitForExitAsync(CancellationToken cancellationToken = default);
}

internal sealed record GuestExecutionRequest
{
    public GuestExecutionRequest(
        string executable,
        IReadOnlyList<string> arguments,
        string? currentDirectory = null,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        GuestProtocolValidation.ValidateExecution(
            new GuestProtocolExecution(
                executable,
                arguments.ToArray(),
                currentDirectory,
                environment is null ? null : new Dictionary<string, string>(environment, StringComparer.Ordinal)));

        Executable = executable;
        Arguments = arguments;
        CurrentDirectory = currentDirectory;
        Environment = environment;
    }

    public string Executable { get; }

    public IReadOnlyList<string> Arguments { get; }

    public string? CurrentDirectory { get; }

    public IReadOnlyDictionary<string, string>? Environment { get; }
}

internal enum GuestOutputStream
{
    StandardOutput,
    StandardError,
}

internal sealed record GuestOutputEvent(long Sequence, GuestOutputStream Stream, ReadOnlyMemory<byte> Data);

internal readonly record struct GuestExecutionResult(int ProcessId, int ExitCode);
