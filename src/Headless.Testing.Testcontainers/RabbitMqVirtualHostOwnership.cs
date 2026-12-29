// Copyright (c) Mahmoud Shaheen. All rights reserved.

using DotNet.Testcontainers.Containers;
using RabbitMQ.Client;

namespace Headless.Testing.Testcontainers;

/// <summary>
/// The virtual host one fixture owns on a RabbitMQ broker it may share. A connection the owner holds into the virtual
/// host marks it alive, and a sweep at startup deletes the virtual hosts no connection is using.
/// </summary>
/// <remarks>
/// A virtual host is created before its owner can connect to it, so the sweep spares one younger than
/// <see cref="_CreationGrace"/>; each virtual host records its creation time in its description for that check.
/// </remarks>
internal sealed class RabbitMqVirtualHostOwnership : IAsyncDisposable
{
    private static readonly TimeSpan _CreationGrace = TimeSpan.FromMinutes(2);

    private readonly IContainer _container;
    private readonly IConnection _leaseConnection;
    private readonly TimeSpan _commandTimeout;

    private RabbitMqVirtualHostOwnership(
        IContainer container,
        string virtualHost,
        IConnection leaseConnection,
        TimeSpan commandTimeout
    )
    {
        _container = container;
        VirtualHost = virtualHost;
        _leaseConnection = leaseConnection;
        _commandTimeout = commandTimeout;
    }

    /// <summary>The virtual host this fixture owns.</summary>
    public string VirtualHost { get; }

    /// <summary>
    /// Sweeps the virtual hosts of dead owners, creates a new one that <paramref name="userName"/> may use, and opens
    /// the connection that keeps it alive.
    /// </summary>
    /// <param name="commandTimeout">
    /// How long each <c>rabbitmqctl</c> command may take, here and in <see cref="DisposeAsync"/>;
    /// <see cref="ContainerExec.DefaultTimeout"/> by default.
    /// </param>
    /// <exception cref="TimeoutException">A <c>rabbitmqctl</c> command did not return within the command timeout.</exception>
    public static async Task<RabbitMqVirtualHostOwnership> CreateAsync(
        IContainer container,
        ushort port,
        string userName,
        string password,
        CancellationToken cancellationToken,
        TimeSpan? commandTimeout = null
    )
    {
        var virtualHost = TestDatabaseOwner.NewId();
        var timeout = commandTimeout ?? ContainerExec.DefaultTimeout;

        await _SweepDeadOwnersAsync(container, timeout, cancellationToken).ConfigureAwait(false);

        var created = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        await _RunAsync(container, ["add_vhost", virtualHost, "--description", created], timeout, cancellationToken)
            .ConfigureAwait(false);
        await _RunAsync(
                container,
                ["set_permissions", "-p", virtualHost, userName, ".*", ".*", ".*"],
                timeout,
                cancellationToken
            )
            .ConfigureAwait(false);

        var factory = new ConnectionFactory
        {
            HostName = container.Hostname,
            Port = port,
            UserName = userName,
            Password = password,
            VirtualHost = virtualHost,
            ClientProvidedName = "headless-testing-owner",
            // The lease is the connection itself; a recovered connection after a broker restart would claim a
            // virtual host a sweep may already have judged dead.
            AutomaticRecoveryEnabled = false,
        };

        var connection = await factory.CreateConnectionAsync(cancellationToken).ConfigureAwait(false);

        return new RabbitMqVirtualHostOwnership(container, virtualHost, connection, timeout);
    }

    /// <summary>Deletes the virtual host, then closes the connection that kept it alive.</summary>
    /// <exception cref="TimeoutException">
    /// The deletion did not return within the command timeout; the virtual host is left for the next fixture's sweep.
    /// </exception>
    public async ValueTask DisposeAsync()
    {
        try
        {
            // No test token is live during disposal; the command timeout is the only bound.
            // allowMissing keeps repeated disposal and disposal after a concurrent sweep idempotent.
            await _RunAsync(
                    _container,
                    ["delete_vhost", VirtualHost],
                    _commandTimeout,
                    CancellationToken.None,
                    allowMissing: true
                )
                .ConfigureAwait(false);
        }
        finally
        {
            await _leaseConnection.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Closes the connection that kept the virtual host alive and leaves the virtual host in place, for an owner whose
    /// container is removed next and takes the virtual host with it.
    /// </summary>
    public ValueTask ReleaseLeaseAsync()
    {
        return _leaseConnection.DisposeAsync();
    }

    private static async Task _SweepDeadOwnersAsync(
        IContainer container,
        TimeSpan timeout,
        CancellationToken cancellationToken
    )
    {
        var virtualHosts = await _RunAsync(
                container,
                ["list_vhosts", "-q", "--no-table-headers", "name", "description"],
                timeout,
                cancellationToken
            )
            .ConfigureAwait(false);

        var candidates = _Rows(virtualHosts)
            .Where(row =>
                string.Equals(TestDatabaseOwner.OwnerOf(row[0]), row[0], StringComparison.Ordinal)
                && (
                    row.Length < 2
                    || !long.TryParse(row[1], CultureInfo.InvariantCulture, out var created)
                    || DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeSeconds(created) > _CreationGrace
                )
            )
            .Select(row => row[0])
            .ToList();

        if (candidates.Count == 0)
        {
            return;
        }

        var connections = await _RunAsync(
                container,
                ["list_connections", "-q", "--no-table-headers", "vhost"],
                timeout,
                cancellationToken
            )
            .ConfigureAwait(false);

        var live = _Rows(connections).Select(row => row[0]).ToHashSet(StringComparer.Ordinal);

        foreach (var virtualHost in candidates.Where(virtualHost => !live.Contains(virtualHost)))
        {
            try
            {
                await _RunAsync(
                        container,
                        ["delete_vhost", virtualHost],
                        timeout,
                        cancellationToken,
                        allowMissing: true
                    )
                    .ConfigureAwait(false);
            }
#pragma warning disable CA1031 // Best-effort housekeeping: a failed or timed-out delete_vhost must not block remaining sweeps or new fixtures.
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
            {
                // Left for a later sweep so one stuck virtual host cannot poison the shared broker.
            }
        }
    }

    private static IEnumerable<string[]> _Rows(string output)
    {
        return output
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(static line => line.Split('\t', StringSplitOptions.TrimEntries));
    }

    private static async Task<string> _RunAsync(
        IContainer container,
        IList<string> arguments,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        bool allowMissing = false
    )
    {
        var result = await RabbitMqCtl
            .ExecAsync(container, arguments, cancellationToken, timeout)
            .ConfigureAwait(false);

        // Another sweeper may delete the same dead virtual host first.
        if (
            result.ExitCode != 0
            && !(allowMissing && result.Stderr.Contains("does not exist", StringComparison.Ordinal))
        )
        {
            throw new InvalidOperationException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"rabbitmqctl {string.Join(' ', arguments)} failed ({result.ExitCode}): {result.Stderr}"
                )
            );
        }

        return result.Stdout;
    }
}
