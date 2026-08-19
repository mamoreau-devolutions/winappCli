// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Diagnostics;
using System.Text;
using WinApp.Cli.ExecutionTargets.Guest;

namespace WinApp.Cli.Tests;

/// <summary>
/// Exercises the real <see cref="GuestProcessRunner"/> (approved sandbox layer 2: a Win32
/// Job-Object-contained process runner) against harmless system commands so structured argument
/// passing, cwd/environment overlay, stdin/EOF, ordered stdout/stderr observation, exact exit
/// codes, and cancellation/descendant-termination behavior are all validated without depending on
/// the wire protocol or any Windows Sandbox host.
/// </summary>
[TestClass]
public class GuestProcessRunnerTests
{
    private static readonly string CmdExe = Path.Join(Environment.SystemDirectory, "cmd.exe");
    private static readonly string PowerShellExe = Path.Join(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");

    private DirectoryInfo _tempDirectory = null!;

    public TestContext TestContext { get; set; } = null!;

    [TestInitialize]
    public void Initialize()
    {
        _tempDirectory = Directory.CreateDirectory(
            Path.Join(Path.GetTempPath(), "winapp-guestprocessrunner-tests", Guid.NewGuid().ToString("N")));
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
            // Best-effort cleanup of the per-test temp directory; a leftover temp folder is harmless.
        }
    }

    [TestMethod]
    public async Task StartAsync_ArgumentsWithSpacesQuotesAndBackslashes_ArePreservedAsDiscreteTokens()
    {
        // ArgumentList (not a hand-built command line) is what GuestProcessExecution uses, so each
        // argument should survive as an exact, discrete token - including embedded spaces, an
        // embedded double-quote, and a trailing backslash (the classic Win32 argv edge cases).
        // powershell.exe (a real compiled console EXE using standard argv parsing) is used as the
        // child instead of cmd.exe, so the assertions exercise real process-boundary argument
        // passing rather than cmd.exe's own command-line re-parsing.
        var scriptPath = Path.Join(_tempDirectory.FullName, "echo-args.ps1");
        await File.WriteAllTextAsync(
            scriptPath,
            "foreach ($a in $args) { Write-Output \"[$a]\" }\r\n",
            TestContext.CancellationToken);

        await using var runner = new GuestProcessRunner();
        await using var execution = await runner.StartAsync(new GuestExecutionRequest(
            PowerShellExe,

            // -ExecutionPolicy Bypass is scoped to this single process invocation only (it does not
            // touch the machine-wide policy); it is required so -File can load the temp script
            // regardless of the host's default execution policy (e.g. Restricted).
            ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", scriptPath, "with spaces", "with\"quote", "trailing\\", "plain"]),
            TestContext.CancellationToken);

        var stdout = await ReadAllTextAsync(execution, GuestOutputStream.StandardOutput, TestContext.CancellationToken);
        var result = await execution.WaitForExitAsync(TestContext.CancellationToken);

        Assert.AreEqual(0, result.ExitCode);
        StringAssert.Contains(stdout, "[with spaces]");
        StringAssert.Contains(stdout, "[with\"quote]");
        StringAssert.Contains(stdout, "[trailing\\]");
        StringAssert.Contains(stdout, "[plain]");
    }

    [TestMethod]
    public async Task StartAsync_WorkingDirectoryAndEnvironmentOverlay_AreAppliedToChildProcess()
    {
        await using var runner = new GuestProcessRunner();
        await using var execution = await runner.StartAsync(new GuestExecutionRequest(
            PowerShellExe,
            ["-NoProfile", "-NonInteractive", "-Command", "(Get-Location).Path; $Env:WINAPP_GUEST_TEST_VAR"],
            currentDirectory: _tempDirectory.FullName,
            environment: new Dictionary<string, string> { ["WINAPP_GUEST_TEST_VAR"] = "guest-overlay-value" }),
            TestContext.CancellationToken);

        var stdout = await ReadAllTextAsync(execution, GuestOutputStream.StandardOutput, TestContext.CancellationToken);
        var result = await execution.WaitForExitAsync(TestContext.CancellationToken);

        Assert.AreEqual(0, result.ExitCode);
        StringAssert.Contains(stdout, _tempDirectory.FullName);
        StringAssert.Contains(stdout, "guest-overlay-value");
    }

    [TestMethod]
    public async Task WriteStandardInputAsync_ThenCompleteStandardInputAsync_ChildObservesExactBytesAndEof()
    {
        await using var runner = new GuestProcessRunner();
        await using var execution = await runner.StartAsync(new GuestExecutionRequest(
            PowerShellExe,
            ["-NoProfile", "-NonInteractive", "-Command", "[Console]::In.ReadToEnd()"]),
            TestContext.CancellationToken);

        var payload = Encoding.UTF8.GetBytes("hello-guest-stdin-body");
        await execution.WriteStandardInputAsync(payload, TestContext.CancellationToken);

        // Explicit EOF: only after this does [Console]::In.ReadToEnd() in the child return, proving
        // the child actually observed end-of-input rather than the read merely timing out.
        await execution.CompleteStandardInputAsync(TestContext.CancellationToken);

        var stdout = await ReadAllTextAsync(execution, GuestOutputStream.StandardOutput, TestContext.CancellationToken);
        var result = await execution.WaitForExitAsync(TestContext.CancellationToken);

        Assert.AreEqual(0, result.ExitCode);
        Assert.AreEqual("hello-guest-stdin-body", stdout.TrimEnd('\r', '\n'));
    }

    [TestMethod]
    public async Task ReadOutputAsync_YieldsAGloballyOrderedSequenceAcrossStdoutAndStderr()
    {
        await using var runner = new GuestProcessRunner();
        await using var execution = await runner.StartAsync(new GuestExecutionRequest(
            PowerShellExe,
            [
                "-NoProfile",
                "-NonInteractive",
                "-Command",
                "Write-Output 'out1'; [Console]::Error.WriteLine('err1'); Write-Output 'out2'; [Console]::Error.WriteLine('err2')",
            ]),
            TestContext.CancellationToken);

        var events = new List<GuestOutputEvent>();
        await foreach (var outputEvent in execution.ReadOutputAsync(TestContext.CancellationToken))
        {
            events.Add(outputEvent);
        }

        var result = await execution.WaitForExitAsync(TestContext.CancellationToken);

        Assert.AreEqual(0, result.ExitCode);
        Assert.IsTrue(events.Count >= 4, $"Expected at least 4 output events, got {events.Count}.");

        // Sequence must be strictly increasing across the combined stream - this is the "one
        // globally ordered sequence... based on agent observation" contract ReadOutputAsync makes,
        // regardless of which of the two independently pumped streams (stdout/stderr) a chunk
        // belongs to.
        for (var i = 1; i < events.Count; i++)
        {
            Assert.IsTrue(events[i].Sequence > events[i - 1].Sequence,
                $"Sequence must be strictly increasing; event {i} had Sequence {events[i].Sequence} after {events[i - 1].Sequence}.");
        }

        var stdoutText = DecodeStream(events, GuestOutputStream.StandardOutput);
        var stderrText = DecodeStream(events, GuestOutputStream.StandardError);

        // Each individual stream is itself sequentially read, so relative order within a stream must
        // be exactly preserved (the child wrote 'out1' strictly before 'out2', and 'err1' strictly
        // before 'err2').
        Assert.IsTrue(stdoutText.IndexOf("out1", StringComparison.Ordinal) < stdoutText.IndexOf("out2", StringComparison.Ordinal),
            "stdout chunks must preserve the child's write order.");
        Assert.IsTrue(stderrText.IndexOf("err1", StringComparison.Ordinal) < stderrText.IndexOf("err2", StringComparison.Ordinal),
            "stderr chunks must preserve the child's write order.");
    }

    [TestMethod]
    public async Task WaitForExitAsync_ReturnsExactExitCodeAndStartedProcessId()
    {
        await using var runner = new GuestProcessRunner();
        await using var execution = await runner.StartAsync(
            new GuestExecutionRequest(CmdExe, ["/c", "exit", "43"]),
            TestContext.CancellationToken);

        var startedProcessId = execution.ProcessId;
        Assert.IsTrue(startedProcessId > 0, "The started process id should be a real, positive PID.");

        var result = await execution.WaitForExitAsync(TestContext.CancellationToken);

        Assert.AreEqual(startedProcessId, result.ProcessId);
        Assert.AreEqual(43, result.ExitCode);
    }

    [TestMethod]
    public async Task WaitForExitAsync_WhenCancelled_TerminatesTheProcessWellBeforeItWouldExitNaturally()
    {
        // A single long-running process (no descendants) gets a generous natural lifetime (60s of
        // ping), then WaitForExitAsync is cancelled almost immediately. If cancellation genuinely
        // tears the process down (via graceful CTRL_BREAK and/or the bounded force-kill fallback)
        // the call returns, and the PID is confirmed gone, in a small fraction of that 60s budget.
        await using var runner = new GuestProcessRunner();
        await using var execution = await runner.StartAsync(
            new GuestExecutionRequest(CmdExe, ["/c", "ping", "-n", "60", "127.0.0.1"]),
            TestContext.CancellationToken);

        var pid = execution.ProcessId;
        Assert.IsFalse(Process.GetProcessById(pid).HasExited, "The process should be running before cancellation.");

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));

        var stopwatch = Stopwatch.StartNew();
        var result = await execution.WaitForExitAsync(cts.Token);
        stopwatch.Stop();

        Assert.IsTrue(stopwatch.Elapsed < TimeSpan.FromSeconds(20),
            $"Cancellation should terminate the process well within the graceful+forced shutdown budget, took {stopwatch.Elapsed}.");
        Assert.IsTrue(await WaitForProcessExitAsync(pid, TestContext.CancellationToken),
            "The process must actually be gone after WaitForExitAsync returns from a cancelled wait.");
        Assert.AreEqual(pid, result.ProcessId);
    }

    [TestMethod]
    public async Task WaitForExitAsync_WhenCancelled_TerminatesDescendantProcessesViaJobObject()
    {
        // powershell.exe's default Ctrl+Break handling does not cleanly exit the process (unlike
        // cmd.exe/ping.exe), so this deterministically exercises the *forced* Job Object fallback
        // path (TerminateJobObject) rather than the graceful CTRL_BREAK path. The root spawns a
        // ping.exe descendant and hands the test its PID via a plain file handshake (no WMI or Win32
        // process enumeration required), mirroring the equivalent DotNetService test's pattern.
        var pidFile = Path.Join(_tempDirectory.FullName, $"descendant_{Guid.NewGuid():N}.pid");
        var script =
            "$ErrorActionPreference = 'Stop'; " +
            "$p = Start-Process -FilePath 'ping.exe' -ArgumentList '-n','60','127.0.0.1' -PassThru -WindowStyle Hidden; " +
            "if ($null -eq $p) { throw 'Start-Process returned no process object' }; " +
            $"Set-Content -LiteralPath '{pidFile.Replace("'", "''")}' -Value $p.Id; " +
            "Wait-Process -Id $p.Id";

        await using var runner = new GuestProcessRunner();
        await using var execution = await runner.StartAsync(
            new GuestExecutionRequest(PowerShellExe, ["-NoProfile", "-NonInteractive", "-Command", script]),
            TestContext.CancellationToken);

        var rootPid = execution.ProcessId;
        Assert.IsFalse(Process.GetProcessById(rootPid).HasExited, "The root process should be running before cancellation.");

        var descendantPid = await WaitForPidFileAsync(pidFile, TimeSpan.FromSeconds(30), TestContext.CancellationToken);
        Assert.IsFalse(Process.GetProcessById(descendantPid).HasExited, "The ping descendant should be running before cancellation.");

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
        var result = await execution.WaitForExitAsync(cts.Token);

        // Both the root AND its ping descendant must be gone: the Job Object's
        // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE + TerminateJobObject tear down the whole tree, not just
        // the process this runner directly started.
        Assert.IsTrue(await WaitForProcessExitAsync(rootPid, TestContext.CancellationToken),
            "The root powershell.exe process should be terminated on cancellation.");
        Assert.IsTrue(await WaitForProcessExitAsync(descendantPid, TestContext.CancellationToken),
            "The ping descendant should be terminated on cancellation (proves Job Object containment killed the whole tree).");
        Assert.AreEqual(rootPid, result.ProcessId);
    }

    private static async Task<string> ReadAllTextAsync(
        IGuestExecution execution, GuestOutputStream stream, CancellationToken cancellationToken)
    {
        var builder = new StringBuilder();
        await foreach (var outputEvent in execution.ReadOutputAsync(cancellationToken))
        {
            if (outputEvent.Stream == stream)
            {
                builder.Append(Encoding.UTF8.GetString(outputEvent.Data.Span));
            }
        }

        return builder.ToString();
    }

    private static string DecodeStream(IReadOnlyList<GuestOutputEvent> events, GuestOutputStream stream)
    {
        var builder = new StringBuilder();
        foreach (var outputEvent in events)
        {
            if (outputEvent.Stream == stream)
            {
                builder.Append(Encoding.UTF8.GetString(outputEvent.Data.Span));
            }
        }

        return builder.ToString();
    }

    /// <summary>Polls until a process id no longer refers to a running process, or the timeout elapses.</summary>
    private static async Task<bool> WaitForProcessExitAsync(int pid, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 150; attempt++)
        {
            try
            {
                if (Process.GetProcessById(pid).HasExited)
                {
                    return true;
                }
            }
            catch (ArgumentException)
            {
                return true;
            }

            await Task.Delay(100, cancellationToken);
        }

        return false;
    }

    /// <summary>
    /// Polls for the PID file written by a spawned PowerShell root and returns the descendant PID it
    /// contains. This is the managed alternative to enumerating the process table for a child of the
    /// root: the root itself reports its child's id, so the test needs no WMI or Win32 interop.
    /// </summary>
    private static async Task<int> WaitForPidFileAsync(string pidFile, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            string? text = null;
            try
            {
                if (File.Exists(pidFile))
                {
                    text = (await File.ReadAllTextAsync(pidFile, cancellationToken)).Trim();
                }
            }
            catch (IOException)
            {
                // Still being written (or replaced) by the root script - fall through and retry.
            }

            if (!string.IsNullOrEmpty(text) && int.TryParse(text, out var pid))
            {
                return pid;
            }

            await Task.Delay(50, cancellationToken);
        }

        throw new TimeoutException($"PID file '{pidFile}' was not written within {timeout}.");
    }
}
