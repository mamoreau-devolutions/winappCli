// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using WinApp.Cli.ExecutionTargets.Guest;
using WinApp.Cli.Helpers;

namespace WinApp.Cli.ExecutionTargets.WindowsSandbox.Guest;

internal static class WindowsSandboxGuestAgent
{
    private const string RunArgument = "--winapp-private-sandbox-agent-run";
    private const string GuestExchangeRoot = @"C:\ProgramData\Microsoft\WinApp\Exchange";
    private const int PollMilliseconds = 20;
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromMilliseconds(500);

    public static bool IsPrivateInvocation(string[] args) =>
        string.Equals(
            Path.GetFileName(Environment.ProcessPath),
            WindowsSandboxAgentStager.AgentFileName,
            StringComparison.OrdinalIgnoreCase);

    public static async Task<int> RunPrivateInvocationAsync(string[] args)
    {
        if (args.Length == 0)
        {
            return StartDetachedAgent();
        }
        if (args is [RunArgument])
        {
            return await RunAsync(ResolveExchangeDirectory(), CancellationToken.None);
        }
        return 64;
    }

    internal static async Task<int> RunAsync(
        string exchangeDirectory,
        CancellationToken cancellationToken)
    {
        try
        {
            var exchange = new WindowsSandboxExchange(exchangeDirectory);
            var hello = await WaitForHelloAsync(exchange, cancellationToken);
            GuestProtocolValidation.Validate(hello);
            var bootNonce = Guid.NewGuid().ToString("N");
            var ready = new GuestProtocolReady(
                hello.TargetId,
                hello.HostEpoch,
                bootNonce,
                hello.OperationId,
                Sequence: 2,
                GuestProtocolVersion.V1,
                new GuestProtocolCapabilities(true, true, true),
                new GuestProtocolBuildInfo(
                    VersionHelper.GetVersionString(),
                    HashCurrentProcess(),
                    RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "x64"));
            GuestProtocolValidation.Validate(ready);
            await exchange.WriteAsync(
                WindowsSandboxGuestProtocolFiles.Ready,
                ready,
                GuestProtocolJsonContext.Default.GuestProtocolReady,
                cancellationToken);

            await using var runner = new GuestProcessRunner();
            var operations = new ConcurrentDictionary<string, AgentOperation>(StringComparer.Ordinal);
            long heartbeatSequence = 2;
            var nextHeartbeat = Stopwatch.GetTimestamp();
            using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

            while (!shutdown.IsCancellationRequested)
            {
                var now = Stopwatch.GetTimestamp();
                if (now >= nextHeartbeat)
                {
                    var heartbeat = new GuestProtocolHeartbeat(
                        ready.TargetId,
                        ready.HostEpoch,
                        ready.GuestBootNonce,
                        ready.OperationId,
                        ++heartbeatSequence,
                        ready.SelectedProtocol);
                    await exchange.WriteAsync(
                        WindowsSandboxGuestProtocolFiles.Heartbeat,
                        heartbeat,
                        GuestProtocolJsonContext.Default.GuestProtocolHeartbeat,
                        shutdown.Token);
                    nextHeartbeat = now + (long)(HeartbeatInterval.TotalSeconds * Stopwatch.Frequency);
                }

                foreach (var fileName in exchange.Enumerate("host-control-"))
                {
                    GuestProtocolControl? control = null;
                    try
                    {
                        control = await exchange.TryReadAsync(
                            fileName,
                            GuestProtocolJsonContext.Default.GuestProtocolControl,
                            deleteAfterRead: true,
                            shutdown.Token);
                        if (control is null)
                        {
                            continue;
                        }

                        ValidateControlIdentity(control, ready);
                        if (control.Kind == GuestProtocolControlKind.Shutdown)
                        {
                            shutdown.Cancel();
                            break;
                        }

                        await ProcessControlAsync(control, runner, operations, exchange, shutdown.Token);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        if (control is not null)
                        {
                            await PublishStartFailureAsync(
                                control,
                                exchange,
                                ex.Message,
                                CancellationToken.None);
                        }
                    }
                }

                await Task.Delay(PollMilliseconds, shutdown.Token);
            }
            return 0;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return 0;
        }
        catch
        {
            return 1;
        }
    }

    private static async Task<GuestProtocolHello> WaitForHelloAsync(
        WindowsSandboxExchange exchange,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            var hello = await exchange.TryReadAsync(
                WindowsSandboxGuestProtocolFiles.Hello,
                GuestProtocolJsonContext.Default.GuestProtocolHello,
                deleteAfterRead: false,
                cancellationToken);
            if (hello is not null)
            {
                return hello;
            }
            await Task.Delay(PollMilliseconds, cancellationToken);
        }
    }

    private static async Task ProcessControlAsync(
        GuestProtocolControl control,
        GuestProcessRunner runner,
        ConcurrentDictionary<string, AgentOperation> operations,
        WindowsSandboxExchange exchange,
        CancellationToken cancellationToken)
    {
        GuestProtocolValidation.Validate(control);
        switch (control.Kind)
        {
            case GuestProtocolControlKind.Start:
            {
                if (control.Sequence != 1 || control.Execution is null ||
                    operations.Count >= GuestProtocolLimits.MaximumConcurrentOperations)
                {
                    throw new InvalidDataException("The guest start control is invalid or exceeds the operation quota.");
                }
                var request = new GuestExecutionRequest(
                    control.Execution.Executable,
                    control.Execution.Arguments,
                    control.Execution.CurrentDirectory,
                    control.Execution.Environment);
                IGuestExecution execution;
                try
                {
                    execution = await runner.StartAsync(request, cancellationToken);
                }
                catch (Exception ex)
                {
                    await PublishStartFailureAsync(control, exchange, ex.Message, cancellationToken);
                    break;
                }
                var operation = new AgentOperation(control, execution, exchange, operations);
                if (!operations.TryAdd(control.OperationId, operation))
                {
                    await execution.DisposeAsync();
                    throw new InvalidDataException("A duplicate guest operation ID was received.");
                }
                await operation.PublishStartedAsync(cancellationToken);
                operation.Start();
                break;
            }
            case GuestProtocolControlKind.StandardInput:
            {
                var operation = GetOperation(control, operations);
                operation.ValidateNextControl(control.Sequence);
                await operation.WriteStandardInputAsync(control.StandardInput!, cancellationToken);
                break;
            }
            case GuestProtocolControlKind.StandardInputEof:
            {
                var operation = GetOperation(control, operations);
                operation.ValidateNextControl(control.Sequence);
                await operation.Execution.CompleteStandardInputAsync(cancellationToken);
                break;
            }
            case GuestProtocolControlKind.Cancel:
            {
                var operation = GetOperation(control, operations);
                operation.ValidateNextControl(control.Sequence);
                await operation.CancelAsync();
                break;
            }
            default:
                throw new InvalidDataException($"Unsupported guest control kind '{control.Kind}'.");
        }
    }

    private static AgentOperation GetOperation(
        GuestProtocolControl control,
        ConcurrentDictionary<string, AgentOperation> operations)
    {
        if (!operations.TryGetValue(control.OperationId, out var operation))
        {
            throw new InvalidDataException("The guest control targeted an unknown operation.");
        }
        return operation;
    }

    private static async Task PublishStartFailureAsync(
        GuestProtocolControl start,
        WindowsSandboxExchange exchange,
        string error,
        CancellationToken cancellationToken)
    {
        var message = new GuestProtocolEvent(
            start.TargetId,
            start.HostEpoch,
            start.GuestBootNonce,
            start.OperationId,
            Sequence: 1,
            start.Protocol,
            GuestProtocolEventKind.Error,
            ProcessId: null,
            Data: null,
            DataSha256: null,
            Error: error);
        await exchange.WriteAsync(
            WindowsSandboxGuestProtocolFiles.Event(start.OperationId, 1),
            message,
            GuestProtocolJsonContext.Default.GuestProtocolEvent,
            cancellationToken);
    }

    private static void ValidateControlIdentity(
        GuestProtocolControl control,
        GuestProtocolReady ready)
    {
        if (control.TargetId != ready.TargetId ||
            control.HostEpoch != ready.HostEpoch ||
            control.GuestBootNonce != ready.GuestBootNonce ||
            control.Protocol != ready.SelectedProtocol)
        {
            throw new InvalidDataException("A stale or foreign guest control was received.");
        }
    }

    private static int StartDetachedAgent()
    {
        var processPath = Environment.ProcessPath
            ?? throw new InvalidOperationException("The guest agent executable path is unavailable.");
        var startInfo = new ProcessStartInfo
        {
            FileName = processPath,
            WorkingDirectory = ResolveExchangeDirectory(),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        startInfo.ArgumentList.Add(RunArgument);
        using var child = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start the detached guest agent.");
        return 0;
    }

    private static string ResolveExchangeDirectory()
    {
        var processPath = Environment.ProcessPath
            ?? throw new InvalidOperationException("The guest agent executable path is unavailable.");
        var namespaceDirectory = Path.GetDirectoryName(processPath)
            ?? throw new InvalidOperationException("The guest agent directory is unavailable.");
        var exchangeNamespace = Path.GetFileName(namespaceDirectory);
        if (exchangeNamespace.Length != 32 || !exchangeNamespace.All(Uri.IsHexDigit))
        {
            throw new InvalidOperationException("The guest agent path does not contain a valid exchange namespace.");
        }
        return Path.Combine(GuestExchangeRoot, exchangeNamespace.ToLowerInvariant());
    }

    private static string HashCurrentProcess()
    {
        var processPath = Environment.ProcessPath
            ?? throw new InvalidOperationException("The guest agent executable path is unavailable.");
        using var stream = new FileStream(
            processPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    private sealed class AgentOperation(
        GuestProtocolControl start,
        IGuestExecution execution,
        WindowsSandboxExchange exchange,
        ConcurrentDictionary<string, AgentOperation> operations) : IDisposable
    {
        private readonly SemaphoreSlim publishLock = new(1, 1);
        private long eventSequence;
        private long nextControlSequence = 2;
        private long inputBytes;
        private long outputBytes;
        private int cancelled;

        public IGuestExecution Execution => execution;

        public void Dispose() => publishLock.Dispose();

        public void Start() => _ = RunAsync();

        public void ValidateNextControl(long sequence)
        {
            if (Interlocked.CompareExchange(ref nextControlSequence, sequence + 1, sequence) != sequence)
            {
                throw new InvalidDataException("Guest control sequence is not contiguous.");
            }
        }

        public async Task PublishStartedAsync(CancellationToken cancellationToken) =>
            await PublishEventAsync(
                GuestProtocolEventKind.ProcessStarted,
                execution.ProcessId,
                null,
                cancellationToken);

        public async Task CancelAsync()
        {
            Interlocked.Exchange(ref cancelled, 1);
            if (execution is GuestProcessExecution local)
            {
                await local.TryCancelAsync();
            }
            else
            {
                await execution.DisposeAsync();
            }
        }

        public async Task WriteStandardInputAsync(byte[] data, CancellationToken cancellationToken)
        {
            if (Interlocked.Add(ref inputBytes, data.Length) >
                GuestProtocolLimits.MaximumInputBytesPerOperation)
            {
                throw new InvalidDataException("Guest stdin exceeded the per-operation quota.");
            }
            await execution.WriteStandardInputAsync(data, cancellationToken);
        }

        private async Task RunAsync()
        {
            try
            {
                await foreach (var item in execution.ReadOutputAsync())
                {
                    if (Interlocked.Add(ref outputBytes, item.Data.Length) >
                        GuestProtocolLimits.MaximumOutputBytesPerOperation)
                    {
                        throw new InvalidDataException("Guest output exceeded the per-operation quota.");
                    }
                    await PublishEventAsync(
                        item.Stream == GuestOutputStream.StandardOutput
                            ? GuestProtocolEventKind.StandardOutput
                            : GuestProtocolEventKind.StandardError,
                        null,
                        item.Data.ToArray(),
                        CancellationToken.None);
                }

                var result = await execution.WaitForExitAsync();
                await PublishResultAsync(result.ProcessId, result.ExitCode, null);
            }
            catch (Exception ex)
            {
                await PublishEventAsync(
                    GuestProtocolEventKind.Error,
                    null,
                    null,
                    CancellationToken.None,
                    ex.Message);
                await PublishResultAsync(execution.ProcessId, null, ex.Message);
            }
            finally
            {
                operations.TryRemove(start.OperationId, out _);
                await execution.DisposeAsync();
                Dispose();
            }
        }

        private async Task PublishResultAsync(int processId, int? exitCode, string? error)
        {
            await publishLock.WaitAsync();
            try
            {
                var sequence = ++eventSequence;
                var message = new GuestProtocolResult(
                    start.TargetId,
                    start.HostEpoch,
                    start.GuestBootNonce,
                    start.OperationId,
                    sequence,
                    start.Protocol,
                    processId,
                    exitCode,
                    Volatile.Read(ref cancelled) != 0,
                    error);
                await exchange.WriteAsync(
                    WindowsSandboxGuestProtocolFiles.Result(start.OperationId),
                    message,
                    GuestProtocolJsonContext.Default.GuestProtocolResult,
                    CancellationToken.None);
            }
            finally
            {
                publishLock.Release();
            }
        }

        private async Task PublishEventAsync(
            GuestProtocolEventKind kind,
            int? processId,
            byte[]? data,
            CancellationToken cancellationToken,
            string? error = null)
        {
            await publishLock.WaitAsync(cancellationToken);
            try
            {
                var sequence = ++eventSequence;
                var message = new GuestProtocolEvent(
                    start.TargetId,
                    start.HostEpoch,
                    start.GuestBootNonce,
                    start.OperationId,
                    sequence,
                    start.Protocol,
                    kind,
                    processId,
                    data,
                    data is null ? null : GuestProtocolValidation.ComputeSha256(data),
                    error);
                await exchange.WriteAsync(
                    WindowsSandboxGuestProtocolFiles.Event(start.OperationId, sequence),
                    message,
                    GuestProtocolJsonContext.Default.GuestProtocolEvent,
                    cancellationToken);
            }
            finally
            {
                publishLock.Release();
            }
        }
    }
}
