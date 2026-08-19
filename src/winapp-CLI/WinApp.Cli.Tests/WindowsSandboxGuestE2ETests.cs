// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using WinApp.Cli.ExecutionTargets;
using WinApp.Cli.ExecutionTargets.Guest;
using WinApp.Cli.ExecutionTargets.WindowsSandbox;
using WinApp.Cli.ExecutionTargets.WindowsSandbox.Guest;
using WinApp.Cli.Helpers;
using WinApp.Cli.Services;

namespace WinApp.Cli.Tests;

[TestClass]
public class WindowsSandboxGuestE2ETests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [Timeout(180_000)]
    public async Task LiveSandbox_BootstrapsAndReturnsExactExitCode()
    {
        if (!IsEnabled())
        {
            Assert.Inconclusive(
                "Set WINAPP_SANDBOX_E2E=1 and WINAPP_SANDBOX_E2E_AGENT=<published winapp.exe> to run the gated live Windows Sandbox guest-transport test.");
        }

        var agentPath = Environment.GetEnvironmentVariable("WINAPP_SANDBOX_E2E_AGENT");
        if (string.IsNullOrWhiteSpace(agentPath) || !File.Exists(agentPath))
        {
            Assert.Inconclusive(
                "WINAPP_SANDBOX_E2E_AGENT must point to a published architecture-matched winapp.exe. testhost cannot be staged as the guest agent.");
        }

        var host = new WindowsSandboxHost();
        if (!host.IsSupportedOperatingSystem)
        {
            Assert.Inconclusive("Windows Sandbox is not supported on this host.");
        }

        var cli = new WindowsSandboxCli(new ProcessRunner());
        var probe = await cli.ListAsync(TestContext.CancellationToken);
        if (!probe.Succeeded)
        {
            Assert.Inconclusive("wsb.exe is not available or failed to list instances: " + probe.Error);
        }

        if (probe.Value is { Count: > 0 })
        {
            Assert.Inconclusive(
                "A Windows Sandbox instance is already running. Stop it before running the gated guest-transport E2E.");
        }

        var stateRoot = Directory.CreateTempSubdirectory("winapp-sandbox-e2e-");
        string? startedId = null;
        try
        {
            var directories = new IsolatedExecutionTargetStateDirectoryProvider(stateRoot.FullName);
            var factory = new WindowsSandboxGuestConnectionFactory(
                cli,
                new WindowsSandboxSessionConnector(),
                new WindowsSandboxAgentStager(directories, agentPath),
                directories,
                new RealPollDelay());
            var store = new WindowsSandboxStateStore(directories);
            var backend = new WindowsSandboxBackend(
                host,
                cli,
                store,
                new WindowsSandboxMutationLock(@"Local\WinApp.Cli.Tests.SandboxE2E." + Guid.NewGuid().ToString("N")),
                factory);

            var ensured = await backend.EnsureAsync(
                new ExecutionTargetRequirements(GuestExecution: true),
                TestContext.CancellationToken);
            Assert.IsTrue(ensured.Succeeded, string.Join("; ", ensured.Diagnostics.Select(item => item.Message)));
            Assert.IsNotNull(ensured.Instance?.GuestConnection);
            startedId = ensured.Instance.ProviderInstanceId;

            using var operationCancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
            operationCancellation.CancelAfter(TimeSpan.FromSeconds(45));
            await using var execution = await ensured.Instance.GuestConnection.StartAsync(
                new GuestExecutionRequest(
                    Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                    ["/c", "echo SANDBOX-E2E& exit 19"]),
                operationCancellation.Token);
            var result = await execution.WaitForExitAsync(operationCancellation.Token);
            Assert.AreEqual(19, result.ExitCode);
        }
        finally
        {
            if (startedId is not null)
            {
                await cli.StopAsync(startedId, TestContext.CancellationToken);
            }

            try
            {
                stateRoot.Delete(recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static bool IsEnabled()
    {
        var value = Environment.GetEnvironmentVariable("WINAPP_SANDBOX_E2E");
        return string.Equals(value, "1", StringComparison.Ordinal) ||
               string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
    }
}

internal sealed class IsolatedExecutionTargetStateDirectoryProvider(string root) : IExecutionTargetStateDirectoryProvider
{
    public DirectoryInfo GetStateRoot() => Directory.CreateDirectory(root);

    public DirectoryInfo GetTargetDirectory(ExecutionTargetRef target) =>
        Directory.CreateDirectory(Path.Combine(root, target.Id.Replace(':', '-')));
}
