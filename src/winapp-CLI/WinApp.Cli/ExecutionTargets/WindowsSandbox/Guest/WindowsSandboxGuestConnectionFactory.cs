// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using WinApp.Cli.ExecutionTargets.Guest;
using WinApp.Cli.Helpers;

namespace WinApp.Cli.ExecutionTargets.WindowsSandbox.Guest;

internal sealed class WindowsSandboxGuestConnectionFactory(
    IWindowsSandboxCli cli,
    IWindowsSandboxSessionConnector sessionConnector,
    IWindowsSandboxAgentStager stager,
    IExecutionTargetStateDirectoryProvider directoryProvider,
    IPollDelay pollDelay) : IWindowsSandboxGuestConnectionFactory
{
    private static readonly TimeSpan HeartbeatStaleAfter = TimeSpan.FromSeconds(5);
    private const int BootstrapTimeoutMilliseconds = 30_000;
    private const int PollMilliseconds = 100;

    public async Task<WindowsSandboxGuestConnectResult> EnsureConnectedAsync(
        string instanceId,
        ExecutionTargetEpoch epoch,
        WindowsSandboxAgentBinding? existingBinding,
        CancellationToken cancellationToken = default)
    {
        if (existingBinding is not null)
        {
            var reuse = await TryReuseAsync(epoch, existingBinding, cancellationToken);
            if (reuse is not null)
            {
                return reuse;
            }
        }

        WindowsSandboxAgentPaths paths;
        try
        {
            paths = stager.Stage(epoch);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return Failure(
                ExecutionTargetDiagnosticCode.WindowsSandboxGuestBootstrapFailed,
                $"Failed to stage the Windows Sandbox guest agent: {ex.Message}");
        }

        var exchange = new WindowsSandboxExchange(paths.HostExchangeDirectory);
        var operationId = Guid.NewGuid().ToString("N");
        var hello = new GuestProtocolHello(
            ExecutionTargetRef.WindowsSandboxDefaultId,
            epoch.Value,
            operationId,
            Sequence: 1,
            GuestProtocolVersion.V1,
            GuestProtocolVersion.V1,
            new GuestProtocolCapabilities(true, true, true),
            new GuestProtocolBuildInfo(paths.BuildVersion, paths.BinarySha256, paths.Architecture));
        try
        {
            await exchange.WriteAsync(
                WindowsSandboxGuestProtocolFiles.Hello,
                hello,
                GuestProtocolJsonContext.Default.GuestProtocolHello,
                cancellationToken);

            var agentShare = await cli.ShareFolderAsync(
                instanceId,
                paths.HostAgentDirectory,
                Path.GetDirectoryName(paths.GuestAgentPath)!,
                allowWrite: false,
                cancellationToken);
            if (!agentShare.Succeeded)
            {
                return Failure(
                    ExecutionTargetDiagnosticCode.WindowsSandboxGuestTransportFailed,
                    $"Failed to share the guest agent: {agentShare.Error}");
            }

            var exchangeShare = await cli.ShareFolderAsync(
                instanceId,
                paths.HostExchangeDirectory,
                paths.GuestExchangeDirectory,
                allowWrite: true,
                cancellationToken);
            if (!exchangeShare.Succeeded)
            {
                return Failure(
                    ExecutionTargetDiagnosticCode.WindowsSandboxGuestTransportFailed,
                    $"Failed to share the guest exchange: {exchangeShare.Error}");
            }

            // ExistingLogin is the only supported layer-2 execution context. The documented way to
            // establish it is wsb connect, which intentionally leaves a visible Sandbox window.
            try
            {
                using (sessionConnector.Connect(instanceId))
                {
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                return Failure(
                    ExecutionTargetDiagnosticCode.WindowsSandboxGuestSessionUnavailable,
                    $"Failed to open the visible Windows Sandbox user session: {ex.Message}");
            }

            var deadline = Environment.TickCount64 + BootstrapTimeoutMilliseconds;
            WindowsSandboxCliResult<bool>? bootstrap = null;
            do
            {
                cancellationToken.ThrowIfCancellationRequested();
                bootstrap = await cli.BootstrapAgentAsync(
                    instanceId,
                    paths.GuestAgentPath,
                    paths.GuestExchangeDirectory,
                    cancellationToken);
                if (bootstrap.Succeeded)
                {
                    break;
                }
                await pollDelay.DelayAsync(PollMilliseconds, cancellationToken);
            }
            while (Environment.TickCount64 < deadline);

            if (bootstrap is null || !bootstrap.Succeeded)
            {
                return Failure(
                    ExecutionTargetDiagnosticCode.WindowsSandboxGuestSessionUnavailable,
                    "Failed to start the Windows Sandbox guest agent in the active user session: " +
                    (bootstrap?.Error ?? "the bootstrap timed out."));
            }

            var ready = await WaitForReadyAsync(exchange, hello, deadline, cancellationToken);
            if (ready is null)
            {
                return Failure(
                    ExecutionTargetDiagnosticCode.WindowsSandboxGuestNegotiationFailed,
                    "The Windows Sandbox guest agent did not publish a compatible ready message.");
            }

            var connection = new WindowsSandboxGuestConnection(exchange, ready, pollDelay);
            var binding = new WindowsSandboxAgentBinding
            {
                ExchangeNamespace = paths.ExchangeNamespace,
                GuestBootNonce = ready.GuestBootNonce,
                ProtocolVersion = ready.SelectedProtocol,
                BuildVersion = ready.Build.Version,
                BinarySha256 = ready.Build.Hash,
                Architecture = ready.Build.Architecture,
               Capabilities = ["guest_execution", "ordered_output", "standard_input"],
            };
            return new WindowsSandboxGuestConnectResult(connection, binding, null, null, BindingChanged: true);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return Failure(
                ExecutionTargetDiagnosticCode.WindowsSandboxGuestTransportFailed,
                $"Windows Sandbox guest transport failed: {ex.Message}");
        }
    }

    private async Task<WindowsSandboxGuestConnectResult?> TryReuseAsync(
        ExecutionTargetEpoch epoch,
        WindowsSandboxAgentBinding binding,
        CancellationToken cancellationToken)
    {
        var target = directoryProvider.GetTargetDirectory(ExecutionTargetRef.WindowsSandboxDefault);
        var path = Path.Combine(target.FullName, "exchange", epoch.Value, binding.ExchangeNamespace);
        var exchange = new WindowsSandboxExchange(path);
        if (!exchange.Root.Exists)
        {
            return null;
        }

        try
        {
            var ready = await exchange.TryReadAsync(
                WindowsSandboxGuestProtocolFiles.Ready,
                GuestProtocolJsonContext.Default.GuestProtocolReady,
                deleteAfterRead: false,
                cancellationToken);
            var heartbeat = await exchange.TryReadAsync(
                WindowsSandboxGuestProtocolFiles.Heartbeat,
                GuestProtocolJsonContext.Default.GuestProtocolHeartbeat,
                deleteAfterRead: false,
                cancellationToken);
            if (ready is null || heartbeat is null)
            {
                return null;
            }
            var currentVersion = ParseVersion(VersionHelper.GetVersionString());
            var guestVersion = ParseVersion(ready.Build.Version);
            if (ready.SelectedProtocol != GuestProtocolVersion.V1 ||
                !ready.Capabilities.GuestExecution ||
                !ready.Capabilities.StandardInput ||
                !ready.Capabilities.OrderedOutput)
            {
                return guestVersion > currentVersion
                    ? Failure(
                        ExecutionTargetDiagnosticCode.WindowsSandboxGuestHostUpdateRequired,
                        "The running Windows Sandbox agent is newer and is not compatible with this winapp host. Update winapp before reconnecting.")
                    : null;
            }
            GuestProtocolValidation.Validate(ready);
            GuestProtocolValidation.Validate(heartbeat);
            if (!MatchesBinding(epoch, binding, ready, heartbeat))
            {
                return null;
            }

            var heartbeatPath = Path.Combine(exchange.Root.FullName, WindowsSandboxGuestProtocolFiles.Heartbeat);
            if (DateTime.UtcNow - File.GetLastWriteTimeUtc(heartbeatPath) > HeartbeatStaleAfter)
            {
                return null;
            }

            var processPath = Environment.ProcessPath
                ?? throw new InvalidOperationException("The current winapp executable path is unavailable.");
            using var processStream = new FileStream(
                processPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            var currentHash = Convert.ToHexStringLower(
                System.Security.Cryptography.SHA256.HashData(processStream));
            if (!string.Equals(currentHash, ready.Build.Hash, StringComparison.Ordinal) &&
                guestVersion <= currentVersion)
            {
                return null;
            }
            return new WindowsSandboxGuestConnectResult(
                new WindowsSandboxGuestConnection(exchange, ready, pollDelay),
                binding,
                null,
                null,
                BindingChanged: false);
        }
        catch (Exception ex) when (ex is IOException or JsonException or ArgumentException or InvalidOperationException or InvalidDataException)
        {
            return null;
        }
    }

    private static bool MatchesBinding(
        ExecutionTargetEpoch epoch,
        WindowsSandboxAgentBinding binding,
        GuestProtocolReady ready,
        GuestProtocolHeartbeat heartbeat) =>
        ready.TargetId == ExecutionTargetRef.WindowsSandboxDefaultId &&
        ready.HostEpoch == epoch.Value &&
        ready.GuestBootNonce == binding.GuestBootNonce &&
        ready.SelectedProtocol == binding.ProtocolVersion &&
        ready.Build.Hash == binding.BinarySha256 &&
        ready.Build.Architecture == binding.Architecture &&
            binding.Capabilities.SequenceEqual(
           new[] { "guest_execution", "ordered_output", "standard_input" },
           StringComparer.Ordinal) &&
        heartbeat.TargetId == ready.TargetId &&
        heartbeat.HostEpoch == ready.HostEpoch &&
        heartbeat.GuestBootNonce == ready.GuestBootNonce &&
        heartbeat.OperationId == ready.OperationId &&
        heartbeat.Protocol == ready.SelectedProtocol;

    private async Task<GuestProtocolReady?> WaitForReadyAsync(
        WindowsSandboxExchange exchange,
        GuestProtocolHello hello,
        long deadline,
        CancellationToken cancellationToken)
    {
        while (Environment.TickCount64 < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var ready = await exchange.TryReadAsync(
                WindowsSandboxGuestProtocolFiles.Ready,
                GuestProtocolJsonContext.Default.GuestProtocolReady,
                deleteAfterRead: false,
                cancellationToken);
            if (ready is not null)
            {
                GuestProtocolValidation.Validate(ready);
                if (ready.TargetId == hello.TargetId &&
                    ready.HostEpoch == hello.HostEpoch &&
                    ready.OperationId == hello.OperationId &&
                    ready.Sequence == 2 &&
                    ready.SelectedProtocol == GuestProtocolVersion.V1 &&
                    ready.Capabilities.GuestExecution &&
                    ready.Capabilities.StandardInput &&
                    ready.Capabilities.OrderedOutput &&
                    ready.Build == hello.Build)
                {
                    return ready;
                }
                return null;
            }
            await pollDelay.DelayAsync(PollMilliseconds, cancellationToken);
        }
        return null;
    }

    private static Version ParseVersion(string value)
    {
        var prerelease = value.IndexOf('-');
        return Version.TryParse(prerelease >= 0 ? value[..prerelease] : value, out var version)
            ? version
            : new Version(0, 0);
    }

    private static WindowsSandboxGuestConnectResult Failure(
        ExecutionTargetDiagnosticCode code,
        string error) =>
        new(null, null, error, code, BindingChanged: false);
}

internal static class WindowsSandboxGuestProtocolFiles
{
    public const string Hello = "host-hello.json";
    public const string Ready = "guest-ready.json";
    public const string Heartbeat = "guest-heartbeat.json";

    public static string Control(string operationId, long sequence) =>
        $"host-control-{operationId}-{sequence:D12}.json";

    public static string Event(string operationId, long sequence) =>
        $"guest-event-{operationId}-{sequence:D12}.json";

    public static string Result(string operationId) =>
        $"guest-result-{operationId}.json";
}
