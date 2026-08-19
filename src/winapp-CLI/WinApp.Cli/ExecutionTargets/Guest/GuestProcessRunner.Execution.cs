// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Diagnostics;
using System.Threading.Channels;

namespace WinApp.Cli.ExecutionTargets.Guest;

/// <summary>
/// A single guest process started by <see cref="GuestProcessRunner"/>, contained by its own
/// <see cref="GuestProcessJob"/>. Implements the provider-neutral <see cref="IGuestExecution"/>
/// contract on top of a real <see cref="Process"/>.
/// </summary>
internal sealed class GuestProcessExecution : IGuestExecution
{
    /// <summary>
    /// Exit code reported when <see cref="TryCancelAsync"/> has to fall back to
    /// <see cref="GuestProcessJob.Terminate"/> because the process did not exit within the graceful
    /// shutdown window. Mirrors <c>STATUS_CONTROL_C_EXIT</c> — the code Windows itself reports for a
    /// console process torn down by a control event — so callers see a familiar value either way.
    /// </summary>
    internal const int ForceKillExitCode = unchecked((int)0xC000013A);

    private static readonly TimeSpan GracefulShutdownTimeout = TimeSpan.FromSeconds(5);

    private readonly Process process;
    private readonly GuestProcessJob job;
    private readonly Channel<GuestOutputEvent> outputChannel;
    private readonly Task pumpsCompletion;
    private readonly SemaphoreSlim stdinLock = new(1, 1);

    // Guards "assign the next sequence number" and "enqueue it" as a single atomic step. Without
    // this, two concurrently racing pumps could each increment the counter and then get reordered
    // before enqueuing (e.g. stdout claims 5, stderr claims 6 and enqueues first, stdout enqueues
    // after) — a reader would then observe Sequence 6 before 5, breaking the "one globally ordered
    // sequence... based on agent observation" contract. Holding this lock across both steps makes
    // enqueue order and Sequence order identical by construction.
    private readonly SemaphoreSlim outputWriteLock = new(1, 1);
    private long sequence;
    private long inputBytes;
    private long outputBytes;
    private int disposed;

    private GuestProcessExecution(Process process, GuestProcessJob job)
    {
        this.process = process;
        this.job = job;

        outputChannel = Channel.CreateUnbounded<GuestOutputEvent>(new UnboundedChannelOptions
        {
            SingleReader = false,
            SingleWriter = false,
            AllowSynchronousContinuations = false,
        });

        // Concurrent draining: stdout and stderr are pumped by independent tasks so a stall on one
        // stream can never starve the other. Both write into the same channel, whose writer
        // serializes concurrent calls, so the sequence number each chunk receives (see PumpAsync)
        // reflects the single, globally ordered sequence this runner actually observed the bytes in.
        var stdoutPump = PumpAsync(process.StandardOutput.BaseStream, GuestOutputStream.StandardOutput);
        var stderrPump = PumpAsync(process.StandardError.BaseStream, GuestOutputStream.StandardError);
        pumpsCompletion = CompleteWhenBothPumpsFinishAsync(stdoutPump, stderrPump);
    }

    /// <inheritdoc/>
    public int ProcessId { get; private init; }

    /// <summary>
    /// Starts <paramref name="request"/> as a real Win32 process inside a fresh, dedicated Job
    /// Object and returns the running <see cref="GuestProcessExecution"/> that owns both.
    /// </summary>
    internal static GuestProcessExecution Start(GuestExecutionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var startInfo = BuildStartInfo(request);
        var job = GuestProcessJob.CreateWithKillOnJobClose();
        var ownsJob = true;
        Process? process = null;
        try
        {
            process = Process.Start(startInfo)
                ?? throw new InvalidOperationException($"Failed to start guest process '{request.Executable}'.");

            // Assign to the job as soon as Start returns — this is the earliest point at which we
            // have a handle to the new process. A handful of instructions of exposure between
            // process creation and this call is an accepted, unavoidable race for any containment
            // approach that starts from a normal (non-suspended) CreateProcess.
            job.Assign(process.SafeHandle);

            var execution = new GuestProcessExecution(process, job) { ProcessId = process.Id };
            ownsJob = false;
            process = null;
            return execution;
        }
        finally
        {
            process?.Dispose();
            if (ownsJob)
            {
                job.Dispose();
            }
        }
    }

    private static ProcessStartInfo BuildStartInfo(GuestExecutionRequest request)
    {
        var startInfo = new ProcessStartInfo(request.Executable)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,

            // A new console process group lets TryCancelAsync deliver CTRL_BREAK to just this
            // process (and any descendants that share its group) without also signalling the
            // runner's own console process group.
            CreateNewProcessGroup = true,
        };

        // ArgumentList (rather than a hand-built command line) so each argument is passed through
        // exactly as given — no shell/quote-splitting surprises at word boundaries, embedded
        // spaces/quotes, or empty-string arguments.
        foreach (var argument in request.Arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        if (!string.IsNullOrEmpty(request.CurrentDirectory))
        {
            startInfo.WorkingDirectory = request.CurrentDirectory;
        }

        if (request.Environment is not null)
        {
            // Overlay only: values are added/overwritten on top of the inherited environment
            // rather than replacing it wholesale.
            foreach (var (key, value) in request.Environment)
            {
                startInfo.Environment[key] = value;
            }
        }

        return startInfo;
    }

    /// <inheritdoc/>
    public async ValueTask WriteStandardInputAsync(
        ReadOnlyMemory<byte> chunk,
        CancellationToken cancellationToken = default)
    {
        if (chunk.Length == 0 || chunk.Length > GuestProtocolLimits.MaximumChunkBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(chunk), "Guest stdin chunks must be non-empty and within the protocol chunk quota.");
        }
        if (Interlocked.Add(ref inputBytes, chunk.Length) >
            GuestProtocolLimits.MaximumInputBytesPerOperation)
        {
            throw new InvalidOperationException("Guest stdin exceeded the per-operation quota.");
        }

        var stdin = process.StandardInput.BaseStream;
        await stdinLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await stdin.WriteAsync(chunk, cancellationToken).ConfigureAwait(false);
            await stdin.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            stdinLock.Release();
        }
    }

    /// <inheritdoc/>
    public async ValueTask CompleteStandardInputAsync(CancellationToken cancellationToken = default)
    {
        await stdinLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Explicit EOF: closing the redirected pipe's write end is what signals end-of-input to
            // the child, distinct from simply never writing anything.
            process.StandardInput.Close();
        }
        finally
        {
            stdinLock.Release();
        }
    }

    /// <inheritdoc/>
    public IAsyncEnumerable<GuestOutputEvent> ReadOutputAsync(CancellationToken cancellationToken = default) =>
        outputChannel.Reader.ReadAllAsync(cancellationToken);

    /// <inheritdoc/>
    public async ValueTask<GuestExecutionResult> WaitForExitAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The only cancellation signal exposed by IGuestExecution: treat it as a request to
            // cancel the guest execution itself (graceful CTRL_BREAK, then a bounded force-kill),
            // not merely as "stop waiting while the process keeps running".
            await TryCancelAsync().ConfigureAwait(false);
        }

        // Guarantee every byte already written by the process has been observed and queued before
        // returning, so a caller that reads output strictly after WaitForExitAsync still sees it.
        await pumpsCompletion.ConfigureAwait(false);

        return new GuestExecutionResult(ProcessId, process.ExitCode);
    }

    /// <summary>
    /// Attempts a graceful shutdown by delivering CTRL_BREAK to the process's console process group
    /// and waiting up to <see cref="GracefulShutdownTimeout"/> for it to exit on its own. If that
    /// fails or times out, force-kills the entire job (the process and every descendant it spawned).
    /// </summary>
    internal async Task TryCancelAsync()
    {
        if (GuestProcessCtrlBreak.TrySend(ProcessId))
        {
            using var gracePeriod = new CancellationTokenSource(GracefulShutdownTimeout);
            try
            {
                await process.WaitForExitAsync(gracePeriod.Token).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException)
            {
                // Graceful shutdown did not complete in time — fall through to the forceful path.
            }
        }

        if (!process.HasExited)
        {
            job.Terminate(unchecked((uint)ForceKillExitCode));
        }

        // TerminateJobObject tears the tree down asynchronously; wait (unbounded — the process is
        // already condemned, so this always completes promptly) so ExitCode is available afterward.
        await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private async Task PumpAsync(Stream stream, GuestOutputStream kind)
    {
        var buffer = new byte[GuestProtocolLimits.MaximumChunkBytes];
        while (true)
        {
            int read;
            try
            {
                read = await stream.ReadAsync(buffer, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                // The pipe was torn down from under us (e.g. the process was force-killed between
                // reads) — treat that the same as a clean end-of-stream.
                break;
            }

            if (read == 0)
            {
                break;
            }
            if (Interlocked.Add(ref outputBytes, read) >
                GuestProtocolLimits.MaximumOutputBytesPerOperation)
            {
                job.Terminate(unchecked((uint)ForceKillExitCode));
                throw new InvalidDataException("Guest output exceeded the per-operation quota.");
            }

            // Copy out of the reusable buffer: the chunk is queued for asynchronous consumption and
            // must not be mutated by the next iteration's read.
            var chunk = new byte[read];
            Buffer.BlockCopy(buffer, 0, chunk, 0, read);

            await outputWriteLock.WaitAsync();
            try
            {
                var chunkSequence = ++sequence;
                await outputChannel.Writer.WriteAsync(new GuestOutputEvent(chunkSequence, kind, chunk));
            }
            finally
            {
                outputWriteLock.Release();
            }
        }
    }

    private async Task CompleteWhenBothPumpsFinishAsync(Task stdoutPump, Task stderrPump)
    {
        try
        {
            await Task.WhenAll(stdoutPump, stderrPump).ConfigureAwait(false);
        }
        finally
        {
            outputChannel.Writer.TryComplete();
        }
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        try
        {
            // Safety net: if the caller disposes without having awaited WaitForExitAsync (e.g. an
            // unhandled exception unwinding the call stack), make sure nothing is left running.
            // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE means disposing the job below would also achieve
            // this, but terminating explicitly first keeps the outcome independent of disposal order.
            if (!process.HasExited)
            {
                job.Terminate(unchecked((uint)ForceKillExitCode));
            }

            await pumpsCompletion.ConfigureAwait(false);
        }
        finally
        {
            job.Dispose();
            stdinLock.Dispose();
            outputWriteLock.Dispose();
            process.Dispose();
        }
    }
}
