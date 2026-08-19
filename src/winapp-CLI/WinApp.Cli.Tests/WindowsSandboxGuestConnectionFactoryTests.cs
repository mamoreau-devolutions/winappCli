// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Runtime.InteropServices;
using System.Security.Cryptography;
using WinApp.Cli.ExecutionTargets;
using WinApp.Cli.ExecutionTargets.Guest;
using WinApp.Cli.ExecutionTargets.WindowsSandbox;
using WinApp.Cli.ExecutionTargets.WindowsSandbox.Guest;
using WinApp.Cli.Helpers;
using WinApp.Cli.Services;

namespace WinApp.Cli.Tests;

[TestClass]
public class WindowsSandboxGuestConnectionFactoryTests
{
    private const string InstanceId = "11111111-1111-1111-1111-111111111111";
    private const string EpochValue = "0123456789abcdef0123456789abcdef";
    private const string Nonce = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string OperationId = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string ExchangeNamespace = "cccccccccccccccccccccccccccccccc";

    private DirectoryInfo _tempDirectory = null!;

    public TestContext TestContext { get; set; } = null!;

    [TestInitialize]
    public void Initialize()
    {
        _tempDirectory = Directory.CreateTempSubdirectory("winapp-guest-factory-");
    }

    [TestCleanup]
    public void Cleanup()
    {
        try
        {
            _tempDirectory.Delete(recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    [TestMethod]
    [Timeout(10_000)]
    public async Task EnsureConnectedAsync_ReusesFreshCompatibleHeartbeat()
    {
        var current = CurrentProcess();
        await WriteLiveBindingAsync(current, DateTime.UtcNow);
        var cli = new FakeWindowsSandboxGuestCli(_tempDirectory.FullName);
        var factory = CreateFactory(cli, Path.Combine(_tempDirectory.FullName, "replacement"));

        var result = await factory.EnsureConnectedAsync(
            InstanceId,
            new ExecutionTargetEpoch(EpochValue),
            CreateBinding(current),
            TestContext.CancellationToken);

        Assert.IsTrue(result.Succeeded);
        Assert.IsFalse(result.BindingChanged);
        Assert.AreEqual(Nonce, result.Binding!.GuestBootNonce);
        Assert.AreEqual(0, cli.ShareCount);
        Assert.AreEqual(0, cli.BootstrapCount);
        Assert.AreEqual(0, cli.ConnectCount);
    }

    [TestMethod]
    [Timeout(10_000)]
    public async Task EnsureConnectedAsync_ReplacesStaleHeartbeat()
    {
        var current = CurrentProcess();
        await WriteLiveBindingAsync(current, DateTime.UtcNow.AddMinutes(-5));
        var replacementRoot = Path.Combine(_tempDirectory.FullName, "replacement");
        Directory.CreateDirectory(replacementRoot);
        var cli = new FakeWindowsSandboxGuestCli(replacementRoot);
        var factory = CreateFactory(cli, replacementRoot);

        var result = await factory.EnsureConnectedAsync(
            InstanceId,
            new ExecutionTargetEpoch(EpochValue),
            CreateBinding(current),
            TestContext.CancellationToken);

        Assert.IsTrue(result.Succeeded, result.Error);
        Assert.IsTrue(result.BindingChanged);
        Assert.AreNotEqual(Nonce, result.Binding!.GuestBootNonce);
        Assert.AreEqual(2, cli.ShareCount);
        Assert.AreEqual(1, cli.BootstrapCount);
        Assert.AreEqual(1, cli.ConnectCount);
    }

    [TestMethod]
    [Timeout(10_000)]
    public async Task EnsureConnectedAsync_FailsWhenNewerGuestRequiresHostUpdate()
    {
        var current = CurrentProcess();
        var newer = current with { Version = "999.0.0" };
        await WriteLiveBindingAsync(
            newer,
            DateTime.UtcNow,
            new GuestProtocolCapabilities(false, true, true));
        var cli = new FakeWindowsSandboxGuestCli(_tempDirectory.FullName);
        var factory = CreateFactory(cli, Path.Combine(_tempDirectory.FullName, "replacement"));

        var result = await factory.EnsureConnectedAsync(
            InstanceId,
            new ExecutionTargetEpoch(EpochValue),
            CreateBinding(newer),
            TestContext.CancellationToken);

        Assert.IsFalse(result.Succeeded);
        Assert.AreEqual(ExecutionTargetDiagnosticCode.WindowsSandboxGuestHostUpdateRequired, result.FailureCode);
        Assert.AreEqual(0, cli.BootstrapCount);
    }

    private WindowsSandboxGuestConnectionFactory CreateFactory(
        FakeWindowsSandboxGuestCli cli,
        string stagedExchangeRoot) =>
        new(
            cli,
            new FakeWindowsSandboxSessionConnector(cli),
            new FakeWindowsSandboxAgentStager(stagedExchangeRoot, CurrentProcess()),
            new FakeExecutionTargetStateDirectoryProvider(_tempDirectory.FullName),
            new ImmediatePollDelay());

    private async Task WriteLiveBindingAsync(
        GuestProtocolBuildInfo build,
        DateTime heartbeatWriteTimeUtc,
        GuestProtocolCapabilities? capabilities = null)
    {
        var exchangeRoot = Path.Combine(_tempDirectory.FullName, "exchange", EpochValue, ExchangeNamespace);
        Directory.CreateDirectory(exchangeRoot);
        var exchange = new WindowsSandboxExchange(exchangeRoot);
        var ready = new GuestProtocolReady(
            ExecutionTargetRef.WindowsSandboxDefaultId,
            EpochValue,
            Nonce,
            OperationId,
            2,
            GuestProtocolVersion.V1,
            capabilities ?? new GuestProtocolCapabilities(true, true, true),
            build);
        await exchange.WriteAsync(
            WindowsSandboxGuestProtocolFiles.Ready,
            ready,
            GuestProtocolJsonContext.Default.GuestProtocolReady,
            TestContext.CancellationToken);
        await exchange.WriteAsync(
            WindowsSandboxGuestProtocolFiles.Heartbeat,
            new GuestProtocolHeartbeat(
                ready.TargetId,
                ready.HostEpoch,
                ready.GuestBootNonce,
                ready.OperationId,
                3,
                ready.SelectedProtocol),
            GuestProtocolJsonContext.Default.GuestProtocolHeartbeat,
            TestContext.CancellationToken);
        File.SetLastWriteTimeUtc(
            Path.Combine(exchangeRoot, WindowsSandboxGuestProtocolFiles.Heartbeat),
            heartbeatWriteTimeUtc);
    }

    private static WindowsSandboxAgentBinding CreateBinding(GuestProtocolBuildInfo build) =>
        new()
        {
            ExchangeNamespace = ExchangeNamespace,
            GuestBootNonce = Nonce,
            ProtocolVersion = GuestProtocolVersion.V1,
            BuildVersion = build.Version,
            BinarySha256 = build.Hash,
            Architecture = build.Architecture,
            Capabilities = ["guest_execution", "ordered_output", "standard_input"],
        };

    private static GuestProtocolBuildInfo CurrentProcess()
    {
        using var stream = new FileStream(
            Environment.ProcessPath!,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        return new GuestProtocolBuildInfo(
            VersionHelper.GetVersionString(),
            Convert.ToHexStringLower(SHA256.HashData(stream)),
            RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.Arm64
                ? "arm64"
                : "x64");
    }
}

internal sealed class FakeWindowsSandboxGuestCli(string hostExchangeRoot) : IWindowsSandboxCli
{
    public int ShareCount { get; private set; }

    public int ConnectCount { get; set; }

    public int BootstrapCount { get; private set; }

    public Task<WindowsSandboxCliResult<IReadOnlyList<string>>> ListAsync(
        CancellationToken cancellationToken = default) =>
        Task.FromResult(WindowsSandboxCliResult<IReadOnlyList<string>>.Success([]));

    public Task<WindowsSandboxCliResult<string>> StartAsync(
        CancellationToken cancellationToken = default) =>
        Task.FromResult(WindowsSandboxCliResult<string>.Success(Guid.NewGuid().ToString("D")));

    public Task<WindowsSandboxCliResult<bool>> StopAsync(
        string instanceId,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(WindowsSandboxCliResult<bool>.Success(true));

    public Task<WindowsSandboxCliResult<bool>> ShareFolderAsync(
        string instanceId,
        string hostPath,
        string sandboxPath,
        bool allowWrite,
        CancellationToken cancellationToken = default)
    {
        ShareCount++;
        return Task.FromResult(WindowsSandboxCliResult<bool>.Success(true));
    }

    public async Task<WindowsSandboxCliResult<bool>> BootstrapAgentAsync(
        string instanceId,
        string agentPath,
        string workingDirectory,
        CancellationToken cancellationToken = default)
    {
        BootstrapCount++;
        var exchange = new WindowsSandboxExchange(hostExchangeRoot);
        GuestProtocolHello? hello = null;
        for (var attempt = 0; attempt < 50 && hello is null; attempt++)
        {
            hello = await exchange.TryReadAsync(
                WindowsSandboxGuestProtocolFiles.Hello,
                GuestProtocolJsonContext.Default.GuestProtocolHello,
                deleteAfterRead: false,
                cancellationToken);
            if (hello is null)
            {
                await Task.Delay(5, cancellationToken);
            }
        }

        if (hello is null)
        {
            return WindowsSandboxCliResult<bool>.Failed(
                WindowsSandboxCliFailure.CommandFailed,
                "The host hello envelope was not published.");
        }

        var ready = new GuestProtocolReady(
            hello.TargetId,
            hello.HostEpoch,
            Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)),
            hello.OperationId,
            2,
            hello.MinimumProtocol,
            hello.Capabilities,
            hello.Build);
        await exchange.WriteAsync(
            WindowsSandboxGuestProtocolFiles.Ready,
            ready,
            GuestProtocolJsonContext.Default.GuestProtocolReady,
            cancellationToken);
        await exchange.WriteAsync(
            WindowsSandboxGuestProtocolFiles.Heartbeat,
            new GuestProtocolHeartbeat(
                ready.TargetId,
                ready.HostEpoch,
                ready.GuestBootNonce,
                ready.OperationId,
                3,
                ready.SelectedProtocol),
            GuestProtocolJsonContext.Default.GuestProtocolHeartbeat,
            cancellationToken);
        return WindowsSandboxCliResult<bool>.Success(true);
    }
}

internal sealed class FakeExecutionTargetStateDirectoryProvider(string root) : IExecutionTargetStateDirectoryProvider
{
    public DirectoryInfo GetStateRoot() => Directory.CreateDirectory(root);

    public DirectoryInfo GetTargetDirectory(ExecutionTargetRef target) =>
        Directory.CreateDirectory(root);
}

internal sealed class FakeWindowsSandboxAgentStager(
    string exchangeRoot,
    GuestProtocolBuildInfo build) : IWindowsSandboxAgentStager
{
    public WindowsSandboxAgentPaths Stage(ExecutionTargetEpoch epoch)
    {
        Directory.CreateDirectory(exchangeRoot);
        return new WindowsSandboxAgentPaths(
            Path.Combine(exchangeRoot, "agent"),
            exchangeRoot,
            @"C:\ProgramData\Microsoft\WinApp\Agents\hash\ns\winapp-guest-agent.exe",
            @"C:\ProgramData\Microsoft\WinApp\Exchange\ns",
            Path.GetFileName(exchangeRoot),
            build.Hash,
            build.Version,
            build.Architecture);
    }
}

internal sealed class FakeWindowsSandboxSessionConnector(FakeWindowsSandboxGuestCli cli) : IWindowsSandboxSessionConnector
{
    public ILaunchedProcess Connect(string instanceId)
    {
        cli.ConnectCount++;
        return new FakeLaunchedProcess(1, 0);
    }
}

internal sealed class ImmediatePollDelay : IPollDelay
{
    public Task DelayAsync(int milliseconds, CancellationToken ct) => Task.CompletedTask;
}
