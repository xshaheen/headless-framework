// Copyright (c) Mahmoud Shaheen. All rights reserved.

using DotNet.Testcontainers.Containers;

namespace Headless.Testing.Testcontainers;

/// <summary>Runs <c>rabbitmqctl</c> in a RabbitMQ container, bounded so a stalled call fails instead of hanging.</summary>
/// <remarks>
/// On ARM64, about one <c>rabbitmqctl</c> process in a thousand hangs for good while its Erlang VM loads the tool's own
/// modules. It has not connected to the node by then, so the command has not taken effect, and running it again is safe
/// for one that changes state too. Only a command that does not return is repeated: one that fails returns its exit code
/// from the first attempt. <see cref="ContainerExec"/> bounds each attempt.
/// </remarks>
internal static class RabbitMqCtl
{
    /// <summary>How many times a call runs before a stall fails it. Each attempt gets an equal share of the bound.</summary>
    internal const int Attempts = 2;

    /// <summary>Runs <c>rabbitmqctl</c> with <paramref name="arguments"/> in <paramref name="container"/>.</summary>
    /// <param name="timeout">
    /// The bound on the whole call, every attempt included; <see cref="ContainerExec.DefaultTimeout"/> by default.
    /// </param>
    /// <exception cref="TimeoutException">The call did not finish within <paramref name="timeout"/>.</exception>
    public static async Task<ExecResult> ExecAsync(
        IContainer container,
        IList<string> arguments,
        CancellationToken cancellationToken,
        TimeSpan? timeout = null
    )
    {
        var perAttempt = (timeout ?? ContainerExec.DefaultTimeout) / Attempts;

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await ContainerExec
                    .ExecAsync(container, ["rabbitmqctl", .. arguments], perAttempt, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (TimeoutException) when (attempt < Attempts)
            {
                // Run again below; the last attempt's timeout surfaces.
            }
        }
    }
}
