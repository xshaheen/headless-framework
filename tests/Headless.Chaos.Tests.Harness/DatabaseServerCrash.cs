// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Docker.DotNet.Models;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using Tests.Toxiproxy;

namespace Tests;

/// <summary>
/// Crashes a database server and starts it again. A cut route leaves the server running with every session it had; a
/// crash also aborts the open transactions, including one whose COMMIT was sent and never answered, and ends every
/// session with its advisory locks, listeners, and prepared statements.
/// </summary>
[PublicAPI]
public static class DatabaseServerCrash
{
    /// <summary>
    /// The server arguments a PostgreSQL container needs before a scenario may crash it. The Testcontainers module turns
    /// <c>synchronous_commit</c> off, so a killed server loses commits it had already acknowledged, and it hands out
    /// sequence values again; no client can recover from either. The module's <c>fsync=off</c> may stay: only the
    /// server dies, not the host whose page cache holds the log it wrote.
    /// </summary>
    public static IReadOnlyList<string> PostgreSqlArguments { get; } = ["-c", "synchronous_commit=on"];

    /// <summary>
    /// Kills the server's container with no shutdown, starts it on the same data, and returns once every route leads to
    /// it again.
    /// </summary>
    /// <remarks>
    /// Docker publishes the restarted container on another host port, so clients must connect through
    /// <paramref name="routes"/>, whose addresses stay the same. The routes stay cut until the server answers, because
    /// another container may have taken the old port by then. The call takes no cancellation token: a scenario that
    /// stopped halfway would leave the next one without a database.
    /// </remarks>
    /// <param name="container">The running container.</param>
    /// <param name="start">Starts the container and returns once its server answers.</param>
    /// <param name="hostPort">Reads the host port the running container publishes.</param>
    /// <param name="routes">Every route that leads to the server.</param>
    /// <returns>How long the server was unreachable.</returns>
    public static async Task<TimeSpan> KillAndRestartAsync(
        IContainer container,
        Func<IContainer, Task> start,
        Func<int> hostPort,
        IReadOnlyList<ToxiproxyProxy> routes
    )
    {
        // wall-clock: the downtime only goes into the run summary
        var clock = TimeProvider.System;
        var killedAt = clock.GetTimestamp();
        await _KillAsync(container.Id).ConfigureAwait(false);

        foreach (var route in routes)
        {
            await route.DisableAsync().ConfigureAwait(false);
        }

        // The container already exited; the stop only makes Testcontainers read its state again, which the start needs
        // to look for the readiness line in this start's log and not in the previous one's.
        await container.StopAsync().ConfigureAwait(false);
        await start(container).ConfigureAwait(false);
        var port = hostPort();

        foreach (var route in routes)
        {
            await route.RepointAsync(port).ConfigureAwait(false);
            await route.EnableAsync().ConfigureAwait(false);
        }

        return clock.GetElapsedTime(killedAt);
    }

    // Testcontainers has no kill: its stop sends SIGTERM first, on which both servers finish their work and close
    // their sessions in order.
    private static async Task _KillAsync(string containerId)
    {
        var endpoint = TestcontainersSettings.OS.DockerEndpointAuthConfig
            ?? throw new InvalidOperationException("No Docker endpoint was found.");
        using var client = endpoint.GetDockerClientBuilder().Build();

        await client
            .Containers.KillContainerAsync(containerId, new ContainerKillParameters { Signal = "SIGKILL" })
            .ConfigureAwait(false);
    }
}
