// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Runtime.InteropServices;
using System.Text;
using WinApp.Cli.ExecutionTargets;
using WinApp.Cli.ExecutionTargets.Guest;
using WinApp.Cli.ExecutionTargets.WindowsSandbox.Guest;
using WinApp.Cli.Helpers;

namespace WinApp.Cli.Tests;

[TestClass]
public class WindowsSandboxGuestAgentTests
{
    private DirectoryInfo _tempDirectory = null!;

    public TestContext TestContext { get; set; } = null!;

    [TestInitialize]
    public void Initialize()
    {
        _tempDirectory = Directory.CreateTempSubdirectory("winapp-guest-agent-");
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
    [Timeout(15_000)]
    public async Task SharedExchange_PublishesReadyHeartbeat()
    {
        var exchange = new WindowsSandboxExchange(_tempDirectory.FullName);
        await WriteHelloAsync(exchange);

        using var agentCancellation = CreateAgentCancellation();
        var agentTask = WindowsSandboxGuestAgent.RunAsync(_tempDirectory.FullName, agentCancellation.Token);
        var ready = await WaitForReadyAsync(exchange);

        Assert.AreEqual(ExecutionTargetRef.WindowsSandboxDefaultId, ready.TargetId);
        Assert.AreEqual(GuestProtocolVersion.V1, ready.SelectedProtocol);
        Assert.AreEqual(32, ready.GuestBootNonce.Length);
        Assert.IsTrue(await WaitForFileAsync(WindowsSandboxGuestProtocolFiles.Heartbeat));

        agentCancellation.Cancel();
        Assert.AreEqual(0, await agentTask);
    }

    [TestMethod]
    [Timeout(20_000)]
    public async Task SharedExchange_StartsCmdAndReturnsExactExitCode()
    {
        var exchange = new WindowsSandboxExchange(_tempDirectory.FullName);
        await WriteHelloAsync(exchange);

        using var agentCancellation = CreateAgentCancellation();
        var agentTask = WindowsSandboxGuestAgent.RunAsync(_tempDirectory.FullName, agentCancellation.Token);
        var ready = await WaitForReadyAsync(exchange);
        await using var connection = new WindowsSandboxGuestConnection(exchange, ready, new RealPollDelay());

        using var operationCancellation = CreateOperationCancellation();
        await using var execution = await connection.StartAsync(
            new GuestExecutionRequest(
                Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                ["/c", "echo OUT& echo ERR 1>&2& exit 17"]),
            operationCancellation.Token);
        var outputTask = ReadAllAsync(execution, operationCancellation.Token);
        var result = await execution.WaitForExitAsync(operationCancellation.Token);
        var output = await outputTask;

        Assert.IsTrue(result.ProcessId > 0);
        Assert.AreEqual(17, result.ExitCode);
        StringAssert.Contains(Decode(output, GuestOutputStream.StandardOutput), "OUT");
        StringAssert.Contains(Decode(output, GuestOutputStream.StandardError), "ERR");

        agentCancellation.Cancel();
        Assert.AreEqual(0, await agentTask);
    }

    [TestMethod]
    [Timeout(20_000)]
    public async Task SharedExchange_StreamsStdinAndStdout()
    {
        var exchange = new WindowsSandboxExchange(_tempDirectory.FullName);
        await WriteHelloAsync(exchange);

        using var agentCancellation = CreateAgentCancellation();
        var agentTask = WindowsSandboxGuestAgent.RunAsync(_tempDirectory.FullName, agentCancellation.Token);
        var ready = await WaitForReadyAsync(exchange);
        await using var connection = new WindowsSandboxGuestConnection(exchange, ready, new RealPollDelay());

        using var operationCancellation = CreateOperationCancellation();
        await using var execution = await connection.StartAsync(
            new GuestExecutionRequest(
                Path.Combine(Environment.SystemDirectory, "findstr.exe"),
                ["/n", "^"]),
            operationCancellation.Token);
        var outputTask = ReadAllAsync(execution, operationCancellation.Token);
        await execution.WriteStandardInputAsync(Encoding.ASCII.GetBytes("payload\r\n"), operationCancellation.Token);
        await execution.CompleteStandardInputAsync(operationCancellation.Token);
        var result = await execution.WaitForExitAsync(operationCancellation.Token);
        var output = await outputTask;

        Assert.AreEqual(0, result.ExitCode);
        StringAssert.Contains(Decode(output, GuestOutputStream.StandardOutput), "payload");

        agentCancellation.Cancel();
        Assert.AreEqual(0, await agentTask);
    }

    private CancellationTokenSource CreateAgentCancellation()
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(12));
        return cts;
    }

    private CancellationTokenSource CreateOperationCancellation()
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(10));
        return cts;
    }

    private async Task WriteHelloAsync(WindowsSandboxExchange exchange)
    {
        var hello = new GuestProtocolHello(
            ExecutionTargetRef.WindowsSandboxDefaultId,
            "0123456789abcdef0123456789abcdef",
            "11111111111111111111111111111111",
            Sequence: 1,
            GuestProtocolVersion.V1,
            GuestProtocolVersion.V1,
            new GuestProtocolCapabilities(true, true, true),
            new GuestProtocolBuildInfo("test-host", "test-hash", Architecture()));
        await exchange.WriteAsync(
            WindowsSandboxGuestProtocolFiles.Hello,
            hello,
            GuestProtocolJsonContext.Default.GuestProtocolHello,
            TestContext.CancellationToken);
    }

    private async Task<GuestProtocolReady> WaitForReadyAsync(WindowsSandboxExchange exchange)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(8));
        while (!cts.IsCancellationRequested)
        {
            try
            {
                var ready = await exchange.TryReadAsync(
                    WindowsSandboxGuestProtocolFiles.Ready,
                    GuestProtocolJsonContext.Default.GuestProtocolReady,
                    deleteAfterRead: false,
                    cts.Token);
                if (ready is not null)
                {
                    return ready;
                }
            }
            catch (InvalidDataException ex)
            {
                throw new TimeoutException(
                    "The guest ready envelope was present but invalid. Exchange files: " +
                    DescribeExchange() +
                    " Error: " +
                    ex.Message,
                    ex);
            }

            await Task.Delay(20, cts.Token);
        }

        throw new TimeoutException("The private guest agent did not become ready. Exchange files: " + DescribeExchange());
    }

    private async Task<bool> WaitForFileAsync(string name)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(3));
        var path = Path.Combine(_tempDirectory.FullName, name);
        while (!cts.IsCancellationRequested)
        {
            if (File.Exists(path))
            {
                return true;
            }

            await Task.Delay(20, cts.Token);
        }

        return false;
    }

    private string DescribeExchange()
    {
        if (!_tempDirectory.Exists)
        {
            return "(missing exchange directory)";
        }

        return string.Join(
            ", ",
            _tempDirectory.EnumerateFiles("*", SearchOption.TopDirectoryOnly).Select(static file => file.Name));
    }

    private static async Task<List<GuestOutputEvent>> ReadAllAsync(
        IGuestExecution execution,
        CancellationToken cancellationToken)
    {
        var events = new List<GuestOutputEvent>();
        await foreach (var item in execution.ReadOutputAsync(cancellationToken))
        {
            events.Add(item);
        }

        return events;
    }

    private static string Decode(
        IEnumerable<GuestOutputEvent> events,
        GuestOutputStream stream) =>
        Encoding.UTF8.GetString(
            events.Where(item => item.Stream == stream)
                .SelectMany(item => item.Data.ToArray())
                .ToArray());

    private static string Architecture() =>
        RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.Arm64
            ? "arm64"
            : "x64";
}
