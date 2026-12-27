// Copyright (c) Mahmoud Shaheen. All rights reserved.

using DotNet.Testcontainers.Containers;

namespace Headless.Testing.Testcontainers;

/// <summary>Runs a command in a container with a bound on how long the caller waits for it.</summary>
/// <remarks>
/// A command can hang in the container without ending its <c>docker exec</c>, and a fixture passes the test run's token,
/// which fires only when the run itself is cancelled. Without a bound such an exec holds a fixture's start or dispose
/// until the module's hang timeout kills it.
/// </remarks>
internal static class ContainerExec
{
    /// <summary>The bound a fixture command takes unless it passes its own; a healthy one returns within seconds.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(1);

    /// <summary>Runs <paramref name="command"/> and waits at most <paramref name="timeout"/> for its result.</summary>
    /// <exception cref="TimeoutException">The command did not return within <paramref name="timeout"/>.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static async Task<ExecResult> ExecAsync(
        IContainer container,
        IList<string> command,
        TimeSpan timeout,
        CancellationToken cancellationToken
    )
    {
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bound.CancelAfter(timeout);

        // The token reaches the Docker call, but an exec whose output stream stalls need not observe it, so the
        // wait itself is bounded too. Keep the task reference so an abandoned exec's later fault is always observed.
        var execTask = container.ExecAsync(command, bound.Token);

        try
        {
            return await execTask.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
            when (!cancellationToken.IsCancellationRequested
                && exception is TimeoutException or OperationCanceledException
            )
        {
            execTask.Forget();

            throw new TimeoutException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"{string.Join(' ', command)} did not return within {timeout.TotalSeconds:0}s."
                ),
                exception
            );
        }
        catch (Exception exception) when (exception is OperationCanceledException or TimeoutException)
        {
            execTask.Forget();
            throw;
        }
    }
}
