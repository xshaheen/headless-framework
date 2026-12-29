// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Headless.Checks;

namespace System.Diagnostics;

/// <summary>Extension methods for running a <see cref="Process"/> from a <see cref="ProcessStartInfo"/> as a task or an asynchronous output stream, plus safe termination.</summary>
public static class HeadlessProcessExtensions
{
    private static readonly TimeSpan _StdioDrainIdleTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan _StdioDrainMaxTimeout = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan KillWaitTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Executes a process asynchronously based on the provided <see cref="ProcessStartInfo"/> configuration
    /// and waits for its completion while supporting cancellation.
    /// </summary>
    /// <param name="psi">The <see cref="ProcessStartInfo"/> containing the configuration for starting the process, such as file path, arguments, and redirections.</param>
    /// <param name="cancellationToken">A token to observe for cancellation of the process execution.</param>
    /// <returns>
    /// A <see cref="Task{TResult}"/> that represents the completion of the process execution.
    /// The result contains a <see cref="ProcessResult"/> with the exit code and captured standard output/error logs.
    /// </returns>
    /// <exception cref="InvalidOperationException">Thrown when the process cannot start.</exception>
    /// <exception cref="OperationCanceledException">Thrown if the operation is canceled via the provided <paramref name="cancellationToken"/>.</exception>
    public static async Task<ProcessResult> RunAsTaskAsync(
        this ProcessStartInfo psi,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        int exitCode;
        var logs = new List<ProcessOutput>();

        using (var process = new Process())
        {
            var processExited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var stdoutDone = psi.RedirectStandardOutput
                ? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
                : null;
            var stderrDone = psi.RedirectStandardError
                ? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
                : null;
            var lastActivityTicks = Stopwatch.GetTimestamp();

            process.StartInfo = psi;
            process.EnableRaisingEvents = true;
            process.Exited += (_, _) => processExited.TrySetResult();

            if (stderrDone is not null)
            {
                process.ErrorDataReceived += (_, e) =>
                {
                    if (e.Data is null)
                    {
                        stderrDone.TrySetResult();
                        return;
                    }

                    Volatile.Write(ref lastActivityTicks, Stopwatch.GetTimestamp());

                    lock (logs)
                    {
                        logs.Add(new ProcessOutput(ProcessOutputType.StandardError, e.Data));
                    }
                };
            }

            if (stdoutDone is not null)
            {
                process.OutputDataReceived += (_, e) =>
                {
                    if (e.Data is null)
                    {
                        stdoutDone.TrySetResult();
                        return;
                    }

                    Volatile.Write(ref lastActivityTicks, Stopwatch.GetTimestamp());

                    lock (logs)
                    {
                        logs.Add(new ProcessOutput(ProcessOutputType.StandardOutput, e.Data));
                    }
                };
            }

            if (!process.Start())
            {
                throw new InvalidOperationException("Cannot start the process");
            }

            var outputReadingStarted = false;
            var errorReadingStarted = false;
            var killedByCancellation = 0;

            try
            {
                if (stderrDone is not null)
                {
                    process.BeginErrorReadLine();
                    errorReadingStarted = true;
                }

                if (stdoutDone is not null)
                {
                    process.BeginOutputReadLine();
                    outputReadingStarted = true;
                }

                if (psi.RedirectStandardInput)
                {
                    _TryCloseStandardInput(process);
                }

                if (process.HasExited)
                {
                    processExited.TrySetResult();
                }

                CancellationTokenRegistration registration = default;

                try
                {
                    if (cancellationToken.CanBeCanceled && !processExited.Task.IsCompleted && !process.HasExited)
                    {
                        registration = cancellationToken.Register(() =>
                        {
                            if (!processExited.Task.IsCompleted && !process.HasExited)
                            {
                                Volatile.Write(ref killedByCancellation, 1);
                                process.TryToKill();
                            }
                        });
                    }

                    try
                    {
                        await processExited.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                        when (Volatile.Read(ref killedByCancellation) == 0 && process.HasExited)
                    {
                        // The OS process exited before cancellation could terminate it, even though the Process.Exited
                        // callback had not yet run on the thread pool; finished work wins.
                        processExited.TrySetResult();
                    }
                }
                finally
                {
                    await registration.DisposeAsync().ConfigureAwait(false);
                }

                if (Volatile.Read(ref killedByCancellation) != 0)
                {
                    throw new OperationCanceledException(cancellationToken);
                }

                await _DrainStdioAsync(
                        process,
                        stdoutDone?.Task,
                        stderrDone?.Task,
                        outputReadingStarted,
                        errorReadingStarted,
                        () => Volatile.Read(ref lastActivityTicks),
                        stopDrainToken: CancellationToken.None
                    )
                    .ConfigureAwait(false);

                exitCode = process.ExitCode;
            }
            catch
            {
                if (!processExited.Task.IsCompleted)
                {
                    process.TryToKill();
                    await _WaitForTerminationBoundedAsync(processExited.Task).ConfigureAwait(false);
                }

                _TryCancelAsyncReads(process, outputReadingStarted, errorReadingStarted);
                throw;
            }
        }

        ProcessOutput[] snapshot;

        lock (logs)
        {
            snapshot = [.. logs];
        }

        return new ProcessResult(exitCode, snapshot);
    }

    /// <summary>
    /// Runs the process described by <paramref name="psi"/> and streams its standard output/error lines as they are
    /// printed, followed by a final exit-code item.
    /// </summary>
    /// <param name="psi">The <see cref="ProcessStartInfo"/> describing the process to start and which streams to redirect.</param>
    /// <param name="cancellationToken">A token that, when canceled, terminates the process tree and ends the enumeration.</param>
    /// <returns>
    /// An <see cref="IAsyncEnumerable{T}"/> that starts the process when enumeration begins and yields each standard
    /// output/error line in arrival order, then exactly one <see cref="ProcessStreamedOutputType.ExitCode"/> item.
    /// Ending the enumeration early, by breaking out of the loop or by cancellation, terminates the process tree.
    /// </returns>
    /// <exception cref="InvalidOperationException">Thrown during enumeration when the process cannot start.</exception>
    /// <exception cref="OperationCanceledException">Thrown during enumeration when <paramref name="cancellationToken"/> is canceled.</exception>
    public static async IAsyncEnumerable<ProcessStreamedOutput> RunAndStreamAsync(
        this ProcessStartInfo psi,
        [EnumeratorCancellation] CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        // stdout and stderr DataReceived callbacks fire on independent thread-pool threads; an unbounded channel
        // accepts concurrent writers and never rejects TryWrite, so neither callback can drop or block on a line.
        var channel = Channel.CreateUnbounded<ProcessStreamedOutput>(
            new UnboundedChannelOptions { SingleReader = true }
        );

        using var stopDrainCts = new CancellationTokenSource();
        var processExited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stdoutDone = psi.RedirectStandardOutput
            ? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
            : null;
        var stderrDone = psi.RedirectStandardError
            ? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
            : null;
        var lastActivityTicks = Stopwatch.GetTimestamp();
        var started = false;
        var outputReadingStarted = false;
        var errorReadingStarted = false;
        Task? exited = null;

        using var process = new Process();

        try
        {
            process.StartInfo = psi;
            process.EnableRaisingEvents = true;
            process.Exited += (_, _) => processExited.TrySetResult();

            if (stderrDone is not null)
            {
                process.ErrorDataReceived += (_, e) =>
                {
                    if (e.Data is null)
                    {
                        stderrDone.TrySetResult();
                        return;
                    }

                    Volatile.Write(ref lastActivityTicks, Stopwatch.GetTimestamp());
                    channel.Writer.TryWrite(new ProcessStreamedOutput(ProcessStreamedOutputType.StandardError, e.Data));
                };
            }

            if (stdoutDone is not null)
            {
                process.OutputDataReceived += (_, e) =>
                {
                    if (e.Data is null)
                    {
                        stdoutDone.TrySetResult();
                        return;
                    }

                    Volatile.Write(ref lastActivityTicks, Stopwatch.GetTimestamp());
                    channel.Writer.TryWrite(
                        new ProcessStreamedOutput(ProcessStreamedOutputType.StandardOutput, e.Data)
                    );
                };
            }

            if (!process.Start())
            {
                throw new InvalidOperationException("Cannot start the process");
            }

            started = true;

            if (stderrDone is not null)
            {
                process.BeginErrorReadLine();
                errorReadingStarted = true;
            }

            if (stdoutDone is not null)
            {
                process.BeginOutputReadLine();
                outputReadingStarted = true;
            }

            if (psi.RedirectStandardInput)
            {
                _TryCloseStandardInput(process);
            }

            if (process.HasExited)
            {
                processExited.TrySetResult();
            }

#pragma warning disable CA2025 // False positive: the finally block awaits this task before it disposes the process, on every path.
            exited = CompleteOnExitAsync(
                process,
                processExited.Task,
                stdoutDone?.Task,
                stderrDone?.Task,
                outputReadingStarted,
                errorReadingStarted,
                () => Volatile.Read(ref lastActivityTicks),
                channel.Writer,
                stopDrainCts.Token
            );
#pragma warning restore CA2025

            await foreach (var item in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                yield return item;
            }
        }
        finally
        {
            if (exited is not null)
            {
                // The consumer stopped before the process exited: by cancellation, an exception, or breaking out of
                // the loop. Kill the tree and stop any lingering stdio drain (for example from a noisy detached
                // grandchild), then wait so the process is not disposed while teardown is still running.
                if (!exited.IsCompleted)
                {
                    process.TryToKill();
                    await stopDrainCts.CancelAsync().ConfigureAwait(false);
                }

                await exited.ConfigureAwait(false);
            }
            else if (started)
            {
                // Post-Start setup threw before _CompleteOnExitAsync started; kill the process so it is not orphaned.
                if (!processExited.Task.IsCompleted)
                {
                    process.TryToKill();
                    await _WaitForTerminationBoundedAsync(processExited.Task).ConfigureAwait(false);
                }

                _TryCancelAsyncReads(process, outputReadingStarted, errorReadingStarted);
            }
        }
    }

    internal static async Task CompleteOnExitAsync(
        Process process,
        Task processExited,
        Task? stdoutDone,
        Task? stderrDone,
        bool outputReadingStarted,
        bool errorReadingStarted,
        Func<long> getLastActivityTicks,
        ChannelWriter<ProcessStreamedOutput> writer,
        CancellationToken stopDrainToken,
        TimeProvider? timeProvider = null
    )
    {
        try
        {
            try
            {
                await processExited.WaitAsync(stopDrainToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stopDrainToken.IsCancellationRequested)
            {
                // The consumer canceled or left the loop early. Bound the teardown wait so a process that resists
                // termination cannot hang RunAndStreamAsync's finally block forever.
                await _WaitForTerminationBoundedAsync(processExited, timeProvider).ConfigureAwait(false);
                _TryCancelAsyncReads(process, outputReadingStarted, errorReadingStarted);
                writer.TryComplete();

                return;
            }

            await _DrainStdioAsync(
                    process,
                    stdoutDone,
                    stderrDone,
                    outputReadingStarted,
                    errorReadingStarted,
                    getLastActivityTicks,
                    stopDrainToken
                )
                .ConfigureAwait(false);

            writer.TryWrite(
                new ProcessStreamedOutput(
                    ProcessStreamedOutputType.ExitCode,
                    process.ExitCode.ToString(CultureInfo.InvariantCulture)
                )
            );

            writer.TryComplete();
        }
        catch (Exception exception)
        {
            // Hand any failure to the reader instead of losing it on an unobserved task.
            writer.TryComplete(exception);
        }
    }

    private static async Task _DrainStdioAsync(
        Process process,
        Task? stdoutDone,
        Task? stderrDone,
        bool outputReadingStarted,
        bool errorReadingStarted,
        Func<long> getLastActivityTicks,
        CancellationToken stopDrainToken
    )
    {
        var pending = (stdoutDone, stderrDone) switch
        {
            (not null, not null) => Task.WhenAll(stdoutDone, stderrDone),
            (not null, null) => stdoutDone,
            (null, not null) => stderrDone,
            _ => Task.CompletedTask,
        };

        var drainStarted = Stopwatch.GetTimestamp();

        while (!pending.IsCompleted)
        {
            if (stopDrainToken.IsCancellationRequested)
            {
                _TryCancelAsyncReads(process, outputReadingStarted, errorReadingStarted);
                return;
            }

            var remainingMax = _StdioDrainMaxTimeout - Stopwatch.GetElapsedTime(drainStarted);

            if (remainingMax <= TimeSpan.Zero)
            {
                _TryCancelAsyncReads(process, outputReadingStarted, errorReadingStarted);
                return;
            }

            var waitWindow = remainingMax < _StdioDrainIdleTimeout ? remainingMax : _StdioDrainIdleTimeout;
            var ticksBefore = getLastActivityTicks();

            try
            {
                await pending.WaitAsync(waitWindow, stopDrainToken).ConfigureAwait(false);
                return;
            }
            catch (TimeoutException)
            {
                // Keep draining up to _StdioDrainMaxTimeout if output lines are still actively arriving; otherwise a
                // detached grandchild is holding the pipe open after the direct process exited.
                if (getLastActivityTicks() == ticksBefore)
                {
                    _TryCancelAsyncReads(process, outputReadingStarted, errorReadingStarted);
                    return;
                }
            }
            catch (OperationCanceledException) when (stopDrainToken.IsCancellationRequested)
            {
                _TryCancelAsyncReads(process, outputReadingStarted, errorReadingStarted);
                return;
            }
        }
    }

    private static async Task _WaitForTerminationBoundedAsync(Task processExited, TimeProvider? timeProvider = null)
    {
        try
        {
            await processExited.WaitAsync(KillWaitTimeout, timeProvider ?? TimeProvider.System).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // Best-effort bounded teardown wait so a stuck process cannot hang cancellation forever.
        }
    }

    private static void _TryCloseStandardInput(Process process)
    {
        try
        {
            process.StandardInput.Close();
        }
        catch (IOException)
        {
            // The child exited before stdin was closed (broken pipe).
        }
    }

    private static void _TryCancelAsyncReads(Process process, bool outputReadingStarted, bool errorReadingStarted)
    {
        if (outputReadingStarted)
        {
            try
            {
                process.CancelOutputRead();
            }
            catch (InvalidOperationException)
            {
                // Output reading already ended or was not active.
            }
        }

        if (errorReadingStarted)
        {
            try
            {
                process.CancelErrorRead();
            }
            catch (InvalidOperationException)
            {
                // Error reading already ended or was not active.
            }
        }
    }

    /// <summary>
    /// Attempts to terminate the specified process and its entire process tree.
    /// If unable to terminate the entire tree, it will attempt to kill only the root process.
    /// </summary>
    /// <param name="process">The instance of the <see cref="Process"/> to be terminated.</param>
    public static void TryToKill(this Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception exception) when (_IsExpectedKillFailure(exception))
        {
            try
            {
                // Try to at least kill the root process
                process.Kill();
            }
            catch (Exception retryException) when (_IsExpectedKillFailure(retryException))
            {
                // Ignore
            }
        }
    }

    private static bool _IsExpectedKillFailure(Exception exception)
    {
        return exception is InvalidOperationException or Win32Exception or NotSupportedException or AggregateException;
    }
}

#region Run And Stream Return Types

/// <summary>A single item streamed by <see cref="HeadlessProcessExtensions.RunAndStreamAsync(ProcessStartInfo,CancellationToken)"/>: an output line or the final exit code.</summary>
/// <param name="Type">Whether this item is standard output, standard error, or the exit code.</param>
/// <param name="Text">The output line text, or the exit code rendered as a string.</param>
public sealed record ProcessStreamedOutput(ProcessStreamedOutputType Type, string Text)
{
    /// <summary>Returns the text, prefixed with <c>"error: "</c> for standard-error items.</summary>
    /// <returns>The formatted representation of this item.</returns>
    public override string ToString()
    {
        return Type switch
        {
            ProcessStreamedOutputType.StandardError => "error: " + Text,
            _ => Text,
        };
    }
}

/// <summary>Identifies the kind of item produced by <see cref="HeadlessProcessExtensions.RunAndStreamAsync(ProcessStartInfo,CancellationToken)"/>.</summary>
/// <remarks>Additional members may be added in future versions; consumers switching on this enum should include a default case.</remarks>
public enum ProcessStreamedOutputType
{
    /// <summary>A line written to standard output.</summary>
    StandardOutput = 0,

    /// <summary>A line written to standard error.</summary>
    StandardError = 1,

    /// <summary>The process exit code, reported once the process terminates.</summary>
    ExitCode = 2,
}

#endregion

#region Run As Task Return Types

/// <summary>The result of running a process to completion via <see cref="HeadlessProcessExtensions.RunAsTaskAsync(ProcessStartInfo,CancellationToken)"/>.</summary>
public sealed class ProcessResult
{
    /// <summary>Initializes a new instance of <see cref="ProcessResult"/> with a defensive snapshot of <paramref name="output"/>.</summary>
    /// <param name="exitCode">The process exit code.</param>
    /// <param name="output">The captured standard output and error lines, in the order they were received.</param>
    public ProcessResult(int exitCode, IReadOnlyList<ProcessOutput> output)
    {
        ExitCode = exitCode;
        Output = new ProcessOutputCollection(output);
    }

    internal ProcessResult(int exitCode, ProcessOutput[] ownedSnapshot)
    {
        ExitCode = exitCode;
        Output = new ProcessOutputCollection(ownedSnapshot);
    }

    /// <summary>Gets the process exit code.</summary>
    public int ExitCode { get; }

    /// <summary>Gets the captured standard output and error lines.</summary>
    public ProcessOutputCollection Output { get; }
}

/// <summary>A single captured output line from a completed process run.</summary>
/// <param name="Type">Whether this line came from standard output or standard error.</param>
/// <param name="Text">The output line text.</param>
public sealed record ProcessOutput(ProcessOutputType Type, string Text)
{
    /// <summary>Returns the text, prefixed with <c>"error: "</c> for standard-error lines.</summary>
    /// <returns>The formatted representation of this line.</returns>
    public override string ToString()
    {
        return Type switch
        {
            ProcessOutputType.StandardError => "error: " + Text,
            _ => Text,
        };
    }
}

/// <summary>A read-only, ordered collection of <see cref="ProcessOutput"/> lines captured from a process run.</summary>
public sealed class ProcessOutputCollection : IReadOnlyList<ProcessOutput>
{
    private readonly ProcessOutput[] _output;

    internal ProcessOutputCollection(IReadOnlyList<ProcessOutput> output)
    {
        Argument.IsNotNull(output);
        _output = [.. output];
    }

    internal ProcessOutputCollection(ProcessOutput[] ownedSnapshot)
    {
        _output = ownedSnapshot;
    }

    /// <summary>Gets the number of captured output lines.</summary>
    public int Count => _output.Length;

    /// <summary>Gets the captured output line at the specified <paramref name="index"/>.</summary>
    /// <param name="index">The zero-based index of the line to retrieve.</param>
    /// <returns>The <see cref="ProcessOutput"/> at <paramref name="index"/>.</returns>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="index"/> is outside the bounds of the collection.</exception>
    public ProcessOutput this[int index] => _output[index];

    /// <summary>Returns an enumerator over the captured output lines.</summary>
    /// <returns>An enumerator for the collection.</returns>
    public IEnumerator<ProcessOutput> GetEnumerator()
    {
        return ((IEnumerable<ProcessOutput>)_output).GetEnumerator();
    }

    IEnumerator IEnumerable.GetEnumerator()
    {
        return GetEnumerator();
    }

    /// <summary>Concatenates every captured line, separated by blank lines, into a single string.</summary>
    /// <returns>All captured output lines joined together.</returns>
    public override string ToString()
    {
        var sb = new StringBuilder();

        foreach (var item in _output)
        {
            sb.Append(item).AppendLine().AppendLine();
        }

        return sb.ToString();
    }
}

/// <summary>Identifies which standard stream a captured <see cref="ProcessOutput"/> line came from.</summary>
/// <remarks>Additional members may be added in future versions; consumers switching on this enum should include a default case.</remarks>
public enum ProcessOutputType
{
    /// <summary>A line written to standard output.</summary>
    StandardOutput = 0,

    /// <summary>A line written to standard error.</summary>
    StandardError = 1,
}

#endregion
