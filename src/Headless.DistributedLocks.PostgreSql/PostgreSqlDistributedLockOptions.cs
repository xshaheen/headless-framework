// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.ConfigurationSchema;
using Npgsql;

namespace Headless.DistributedLocks.PostgreSql;

/// <summary>
/// Configuration options for the PostgreSQL advisory-lock distributed-lock provider. Exactly one of
/// <see cref="ConnectionString"/> or <see cref="DataSource"/> must be set; an injected
/// <see cref="DataSource"/> is used as-is and is never disposed by the provider.
/// </summary>
[PublicAPI]
[ConfigurationSchema(SectionPath, ExclusionPaths = [nameof(DataSource)])]
public sealed class PostgreSqlDistributedLockOptions
{
    /// <summary>
    /// The canonical configuration section path for PostgreSQL distributed-lock options
    /// (<c>Headless:DistributedLocks:PostgreSql</c>).
    /// </summary>
    public const string SectionPath = "Headless:DistributedLocks:PostgreSql";

    /// <summary>
    /// Gets or sets the Npgsql connection string used to build the provider-owned
    /// <see cref="NpgsqlDataSource"/>. Ignored when <see cref="DataSource"/> is set.
    /// </summary>
    public string? ConnectionString { get; set; }

    /// <summary>
    /// Gets or sets a caller-owned <see cref="NpgsqlDataSource"/> to use instead of building one from
    /// <see cref="ConnectionString"/>. When set, the provider uses this data source as-is and never
    /// disposes it; configure keepalive and pooling on this instance directly.
    /// </summary>
    /// <remarks>
    /// This member is deliberately typed as the provider-native <see cref="NpgsqlDataSource"/> rather than an
    /// abstraction: the provider needs full-fidelity Npgsql behavior (pooling, keepalive, multi-host, and
    /// <c>StateChange</c> semantics) that a generic <see cref="System.Data.Common.DbDataSource"/> cannot guarantee, and
    /// this package is Npgsql-specific by contract, so the coupling is intentional.
    /// </remarks>
    public NpgsqlDataSource? DataSource { get; set; }

    /// <summary>
    /// Gets or sets the prefix prepended to every resource name before it is encoded into an
    /// advisory-lock key. Defaults to <see cref="DistributedLockOptions.DefaultKeyPrefix"/>. Must not
    /// be empty.
    /// </summary>
    public string KeyPrefix { get; set; } = DistributedLockOptions.DefaultKeyPrefix;

    /// <summary>
    /// Gets or sets the maximum duration a waiter sleeps between consecutive acquisition attempts when
    /// no push-based release signal arrives. Must be greater than <see cref="TimeSpan.Zero"/> and at
    /// most 30 seconds. Defaults to 100 ms.
    /// </summary>
    public TimeSpan PollingFallback { get; set; } = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// Gets or sets a value indicating whether the provider publishes and listens for release signals
    /// over a PostgreSQL <c>LISTEN/NOTIFY</c> channel. When <see langword="true"/> (the default), a
    /// background <c>LISTEN</c> loop wakes blocked acquirers immediately on release rather than waiting
    /// for the next polling interval. When <see langword="false"/>, only the local in-process signal
    /// and the polling fallback are used.
    /// </summary>
    public bool EnablePushWakeup { get; set; } = true;

    /// <summary>
    /// Per-command timeout applied to every advisory-lock, release, count, fencing, and notify command.
    /// Bounds the wait independently of the supplied <see cref="DataSource"/> (whose own CommandTimeout
    /// may be 0/unbounded), so a half-open TCP connection cannot hang an acquire or release indefinitely.
    /// </summary>
    public TimeSpan CommandTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// TCP keepalive interval applied when the provider builds its own <see cref="NpgsqlDataSource"/>
    /// from <see cref="ConnectionString"/> and the connection string does not already specify one.
    /// Connection-scoped locks detect a silently-dropped idle holder through Npgsql's
    /// <c>StateChange</c> event, which only fires promptly when keepalive probes are enabled. Set to
    /// <see cref="TimeSpan.Zero"/> to leave keepalive disabled (the Npgsql default). Ignored when an
    /// <see cref="DataSource"/> is injected — configure keepalive on that data source yourself.
    /// </summary>
    /// <remarks>
    /// Keepalive is complementary to the active connection monitor (which probes the holding connection
    /// with a bounded-timeout server-side query): keepalive makes <c>StateChange</c> surface a dead socket
    /// faster, while the monitor is the authoritative active death check.
    /// </remarks>
    public TimeSpan KeepAlive { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Set by the parameterless <c>UsePostgreSql()</c> when it takes the <c>AddPostgreSqlSql</c> connection string:
    /// the lock then opens plain connections on Npgsql's pool for that string, which the other features on it already
    /// share, instead of building a second pool, and leaves the string (and its KeepAlive) as the application set it.
    /// </summary>
    internal bool UseSharedConnectionPool { get; set; }
}

internal sealed class PostgreSqlDistributedLockOptionsValidator : AbstractValidator<PostgreSqlDistributedLockOptions>
{
    public PostgreSqlDistributedLockOptionsValidator()
    {
        RuleFor(x => x.KeyPrefix).NotEmpty();
        RuleFor(x => x.PollingFallback).GreaterThan(TimeSpan.Zero).LessThanOrEqualTo(TimeSpan.FromSeconds(30));
        RuleFor(x => x.CommandTimeout).GreaterThan(TimeSpan.Zero).LessThanOrEqualTo(TimeSpan.FromMinutes(10));
        RuleFor(x => x.KeepAlive).GreaterThanOrEqualTo(TimeSpan.Zero);
        RuleFor(x => x)
            .Must(x => x.DataSource is not null || !string.IsNullOrWhiteSpace(x.ConnectionString))
            .WithMessage(
                $"{nameof(PostgreSqlDistributedLockOptions.ConnectionString)} or {nameof(PostgreSqlDistributedLockOptions.DataSource)} is required."
            );
        RuleFor(x => x)
            .Must(x => !PostgresDataSourceFactory.IsMultiplexing(x.DataSource?.ConnectionString ?? x.ConnectionString))
            .WithMessage(
                "PostgreSQL distributed locks need a connection without Multiplexing: a session advisory lock lives on one "
                    + "physical connection, which multiplexing does not bind. Remove Multiplexing=true from the lock's "
                    + "connection string or data source, or give the lock its own connection string."
            );
    }
}
