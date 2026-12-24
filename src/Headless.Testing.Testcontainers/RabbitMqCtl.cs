// Copyright (c) Mahmoud Shaheen. All rights reserved.

using DotNet.Testcontainers.Containers;

namespace Headless.Testing.Testcontainers;

/// <summary>Runs <c>rabbitmqctl</c> in a RabbitMQ container, bounded so a stalled call fails instead of hanging.</summary>
/// <remarks>
/// A <c>rabbitmqctl</c> process occasionally stalls at startup and never reaches the node. A stalled read-only
/// <c>list_*</c> call is asked again, because asking again cannot change broker state; a command that changes state gets
/// one attempt, so a stall fails it. <see cref="ContainerExec"/> bounds each attempt.
/// </remarks>
internal static class RabbitMqCtl
{
    /// <summary>How many times a read-only call runs before a stall fails it. Each attempt gets an equal share of the bound.</summary>
    internal const int ReadOnlyAttempts = 3;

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
        var attempts = IsReadOnly(arguments) ? ReadOnlyAttempts : 1;
        var perAttempt = (timeout ?? ContainerExec.DefaultTimeout) / attempts;

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await ContainerExec
                    .ExecAsync(container, ["rabbitmqctl", .. arguments], perAttempt, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (TimeoutException) when (attempt < attempts)
            {
                // Asked again below; the last attempt's timeout surfaces.
            }
        }
    }

    /// <summary>Whether the command only reads broker state, so running it again after a stall is safe.</summary>
    internal static bool IsReadOnly(IList<string> arguments) =>
        arguments.Count > 0 && arguments[0].StartsWith("list_", StringComparison.Ordinal);
}
