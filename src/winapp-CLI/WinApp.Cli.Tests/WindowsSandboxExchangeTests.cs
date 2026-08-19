// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using WinApp.Cli.ExecutionTargets;
using WinApp.Cli.ExecutionTargets.WindowsSandbox;
using WinApp.Cli.ExecutionTargets.WindowsSandbox.Guest;

namespace WinApp.Cli.Tests;

[TestClass]
public class WindowsSandboxExchangeTests
{
    private DirectoryInfo _root = null!;
    private WindowsSandboxExchange _exchange = null!;

    public TestContext TestContext { get; set; } = null!;

    [TestInitialize]
    public void Initialize()
    {
        _root = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), "winapp-wsb-exchange-tests", Guid.NewGuid().ToString("N")));
        _exchange = new WindowsSandboxExchange(_root.FullName);
    }

    [TestCleanup]
    public void Cleanup()
    {
        try
        {
            if (_root.Exists)
            {
                _root.Delete(recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    [TestMethod]
    public async Task WriteAndReadAsync_PublishesCompleteStrictEnvelope()
    {
        var state = new WindowsSandboxTargetState
        {
            Schema = WindowsSandboxTargetState.CurrentSchema,
            TargetId = ExecutionTargetRef.WindowsSandboxDefaultId,
            ProviderInstanceId = "sandbox",
            Epoch = "0123456789abcdef0123456789abcdef",
            Revision = 1,
            CreatedAtUtc = "2026-08-19T12:00:00Z",
        };

        await _exchange.WriteAsync(
            "host-hello.json",
            state,
            WindowsSandboxStateJsonContext.Default.WindowsSandboxTargetState,
            TestContext.CancellationToken);
        var roundTrip = await _exchange.TryReadAsync(
            "host-hello.json",
            WindowsSandboxStateJsonContext.Default.WindowsSandboxTargetState,
            deleteAfterRead: true,
            TestContext.CancellationToken);

        Assert.IsNotNull(roundTrip);
        Assert.AreEqual(state.Epoch, roundTrip.Epoch);
        Assert.IsFalse(File.Exists(Path.Combine(_root.FullName, "host-hello.json")));
        Assert.AreEqual(0, _root.GetFiles("*.tmp").Length);
    }

    [TestMethod]
    public async Task TryReadAsync_RejectsOversizedEnvelope()
    {
        await File.WriteAllBytesAsync(
            Path.Combine(_root.FullName, "guest-ready.json"),
            new byte[WindowsSandboxExchange.MaximumEnvelopeBytes + 1],
            TestContext.CancellationToken);

        await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
            _exchange.TryReadAsync(
                "guest-ready.json",
                WindowsSandboxStateJsonContext.Default.WindowsSandboxTargetState,
                deleteAfterRead: false,
                TestContext.CancellationToken));
    }

    [TestMethod]
    public void ExchangeNames_RejectTraversalAndNestedPaths()
    {
        Assert.ThrowsExactly<ArgumentException>(() => _exchange.Enumerate("../"));
        Assert.ThrowsExactly<ArgumentException>(() => _exchange.Enumerate("child\\"));
    }
}
