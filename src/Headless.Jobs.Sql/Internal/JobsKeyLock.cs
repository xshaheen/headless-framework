// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers.Binary;
using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Headless.Sql;

namespace Headless.Jobs.Internal;

/// <summary>
/// Transaction-owned advisory locks on logical identities that may not have a row yet. Every method needs the
/// session's transaction, which releases the locks when it ends.
/// </summary>
internal static class JobsKeyLock
{
    /// <summary>How long one keyed write waits, in total, for every lock it asks for.</summary>
    internal static readonly TimeSpan DefaultLockTimeout = TimeSpan.FromSeconds(30);

    internal static Task AcquireAsync(
        JobsSession session,
        JobKeyScope scope,
        JobKey key,
        CancellationToken cancellationToken
    )
    {
        return AcquireAsync(session, scope, key, DefaultLockTimeout, cancellationToken);
    }

    internal static Task AcquireAsync(
        JobsSession session,
        JobKeyScope scope,
        JobKey key,
        TimeSpan lockTimeout,
        CancellationToken cancellationToken
    )
    {
        // Length-delimited scope avoids ambiguous separators. A digest collision only serializes unrelated keys.
        var identity = string.Create(
            CultureInfo.InvariantCulture,
            $"jobs:key:{scope.TenantId?.Length ?? -1}:{scope.TenantId}{scope.Function.Length}:{scope.Function}{key.Value.Length}:{key.Value}"
        );

        return _AcquireAsync(session, [identity], lockTimeout, cancellationToken);
    }

    /// <summary>
    /// Locks an idempotency reservation identity. Takes the raw canonical parts rather than <see cref="JobKey" /> and
    /// <see cref="JobKeyScope" /> because the composed identity exceeds their name bound.
    /// </summary>
    internal static Task AcquireIdempotencyAsync(
        JobsSession session,
        string scopeKey,
        string function,
        string contractVersion,
        string idempotencyKey,
        CancellationToken cancellationToken
    )
    {
        var identity = string.Create(
            CultureInfo.InvariantCulture,
            $"jobs:idem:{scopeKey.Length}:{scopeKey}{function.Length}:{function}{contractVersion.Length}:{contractVersion}{idempotencyKey.Length}:{idempotencyKey}"
        );

        return _AcquireAsync(session, [identity], DefaultLockTimeout, cancellationToken);
    }

    /// <summary>
    /// Locks one cron instant, which may have no row yet, so only its first writers wait on each other. A range lock
    /// on the index would also block writers of neighbouring instants and deadlock them.
    /// </summary>
    internal static Task AcquireCronInstantAsync(
        JobsSession session,
        Guid cronJobId,
        DateTimeOffset scheduledAt,
        CancellationToken cancellationToken
    )
    {
        var identity = string.Create(
            CultureInfo.InvariantCulture,
            $"jobs:instant:{cronJobId:D}:{scheduledAt.UtcTicks}"
        );

        return _AcquireAsync(session, [identity], DefaultLockTimeout, cancellationToken);
    }

    /// <summary>
    /// Locks the cluster-concurrency slot of each function, in the order given. Every caller passes the functions in
    /// ordinal order and takes these locks before any row lock, so two claims never wait on each other in a cycle.
    /// </summary>
    internal static Task AcquireClusterSlotsAsync(
        JobsSession session,
        IReadOnlyList<string> functions,
        CancellationToken cancellationToken
    )
    {
        var identities = functions
            .Select(function => string.Create(CultureInfo.InvariantCulture, $"jobs:slots:{function.Length}:{function}"))
            .ToArray();

        return _AcquireAsync(session, identities, DefaultLockTimeout, cancellationToken);
    }

    /// <summary>Serializes schedule-policy changes, whose versions are computed from the whole stored graph.</summary>
    internal static Task AcquireSchedulePoliciesAsync(JobsSession session, CancellationToken cancellationToken)
    {
        // SQLite's database write lock already serializes every writer.
        return session.Tables.IsSqlite
            ? Task.CompletedTask
            : _AcquireAsync(session, ["jobs:schedule-policies"], DefaultLockTimeout, cancellationToken);
    }

    /// <summary>
    /// Locks workflow signal keys in stable ordinal order. Call before acquiring any row lock, so concurrent enqueues
    /// and signal deliveries cannot deadlock.
    /// </summary>
    internal static Task AcquireSignalKeysAsync(
        JobsSession session,
        IEnumerable<(string ScopeKey, string SignalName, string Occurrence)> keys,
        CancellationToken cancellationToken
    )
    {
        // SQLite's database write lock already serializes every writer.
        if (session.Tables.IsSqlite)
        {
            return Task.CompletedTask;
        }

        var ordered = keys.Distinct()
            .OrderBy(static k => k.ScopeKey, StringComparer.Ordinal)
            .ThenBy(static k => k.SignalName, StringComparer.Ordinal)
            .ThenBy(static k => k.Occurrence, StringComparer.Ordinal)
            .Select(static k =>
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"jobs:sig:{k.ScopeKey.Length}:{k.ScopeKey}{k.SignalName.Length}:{k.SignalName}{k.Occurrence.Length}:{k.Occurrence}"
                )
            )
            .ToArray();

        return ordered.Length == 0
            ? Task.CompletedTask
            : _AcquireAsync(session, ordered, DefaultLockTimeout, cancellationToken);
    }

    /// <summary>
    /// Locks a <c>(ScopeKey, SignalName)</c> pair to serialize unmatched early-reply quota counting and insertion.
    /// Acquire it before the single-key signal lock and before any row lock, so multi-send units of work and multi-key
    /// enqueues cannot form a lock cycle.
    /// </summary>
    internal static Task AcquireSignalQuotaLockAsync(
        JobsSession session,
        string scopeKey,
        string signalName,
        CancellationToken cancellationToken
    )
    {
        if (session.Tables.IsSqlite)
        {
            return Task.CompletedTask;
        }

        var identity = string.Create(
            CultureInfo.InvariantCulture,
            $"jobs:sigcap:{scopeKey.Length}:{scopeKey}{signalName.Length}:{signalName}"
        );

        return _AcquireAsync(session, [identity], DefaultLockTimeout, cancellationToken);
    }

    internal static Task AcquireRunsAsync(
        JobsSession session,
        IEnumerable<Guid> runIds,
        CancellationToken cancellationToken
    )
    {
        return AcquireRunsAsync(session, runIds, DefaultLockTimeout, cancellationToken);
    }

    internal static Task AcquireRunsAsync(
        JobsSession session,
        IEnumerable<Guid> runIds,
        TimeSpan lockTimeout,
        CancellationToken cancellationToken
    )
    {
        // SQLite cannot hold keyed rows, so its ordinary writes need no key fence.
        if (session.Tables.IsSqlite)
        {
            return Task.CompletedTask;
        }

        var identities = runIds.Distinct().Order().Select(static id => "jobs:run:" + id.ToString("D")).ToArray();

        return identities.Length == 0
            ? Task.CompletedTask
            : _AcquireAsync(session, identities, lockTimeout, cancellationToken);
    }

    private static async Task _AcquireAsync(
        JobsSession session,
        string[] identities,
        TimeSpan lockTimeout,
        CancellationToken cancellationToken
    )
    {
        if (session.Tables.IsSqlite)
        {
            throw new NotSupportedException("Keyed Jobs require PostgreSQL, SQL Server, or the in-memory provider.");
        }

        if (session.Transaction is null)
        {
            throw new InvalidOperationException("A transaction is required for a keyed Jobs write.");
        }

        var digests = identities.Select(static identity => SHA256.HashData(Encoding.UTF8.GetBytes(identity))).ToArray();
        await using var command = session.Command(session.Tables.IsPostgreSql ? _PostgreSqlBatch : _SqlServerBatch);
        // The server bounds the whole batch; transport cancellation must not win an ordinary contention timeout.
        command.DbCommand.CommandTimeout = (int)Math.Ceiling(lockTimeout.TotalSeconds * 2);
        // Milliseconds, so a budget below a second or with a fraction of one is honored as given.
        command.Int32("timeout", (int)lockTimeout.TotalMilliseconds);

        if (session.Tables.IsPostgreSql)
        {
            _AddArray(
                command.DbCommand,
                "keys",
                [.. digests.Select(static digest => BinaryPrimitives.ReadInt64LittleEndian(digest))]
            );
        }
        else
        {
            // One JSON parameter avoids SQL Server's parameter limit for large bulk writes. Only the fixed prefix and
            // hexadecimal digits enter it, so no escaping is needed.
            command.Text(
                "keys",
                "[\""
                    + string.Join(
                        "\",\"",
                        digests.Select(static digest => "jobs:key:" + Convert.ToHexStringLower(digest))
                    )
                    + "\"]"
            );
        }

        var result = await SqlCancellation
            .ObserveAsync(command.DbCommand.ExecuteScalarAsync(cancellationToken), cancellationToken)
            .ConfigureAwait(false);

        if (result is int acquired && acquired == identities.Length)
        {
            return;
        }

        if (result is int failure && failure < 0)
        {
            // sp_getapplock returns -3 without raising error 1205 when the waiter is chosen as a deadlock victim;
            // surface it as a transient deadlock so retry loops replay the attempt.
            if (failure == -3)
            {
                throw new JobsKeyLockDeadlockException(
                    "Transaction-owned Jobs key lock request was chosen as a deadlock victim (sp_getapplock status -3)."
                );
            }

            throw new InvalidOperationException(
                $"Transaction-owned Jobs key lock failed with status {failure.ToString(CultureInfo.InvariantCulture)}."
            );
        }

        throw new TimeoutException("Could not acquire the transaction-owned Jobs key lock.");
    }

    // Npgsql types an array parameter from its CLR element type.
    private static void _AddArray(DbCommand command, string name, long[] values)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = values;
        command.Parameters.Add(parameter);
    }

    // Retries only the first unavailable lock, preserving the supplied order and the already acquired prefix.
    // Try-locks return normally on contention, keeping the caller transaction and its settings intact.
    private const string _PostgreSqlBatch = """
        WITH RECURSIVE attempts(position, acquired) AS (
            VALUES (0, true)
            UNION ALL
            SELECT next.position, pg_try_advisory_xact_lock((@keys)[next.position])
            FROM attempts
            CROSS JOIN LATERAL (
                SELECT attempts.position + CASE WHEN attempts.acquired THEN 1 ELSE 0 END AS position
            ) AS next
            CROSS JOIN LATERAL (
                SELECT pg_sleep(CASE WHEN attempts.acquired THEN 0 ELSE 0.05 END)
            ) AS pause
            WHERE next.position <= cardinality(@keys)
              AND pg_catalog.clock_timestamp() < pg_catalog.statement_timestamp() + make_interval(secs => @timeout / 1000.0)
        )
        SELECT COALESCE(max(position) FILTER (WHERE acquired), 0) FROM attempts;
        """;

    // A lock-timeout result (-1) retries the same lock until the server clock spends the budget, because the engine's
    // wait timer can fire hundreds of milliseconds early, which would end the wait short.
    private const string _SqlServerBatch = """
        DECLARE @started datetime2 = SYSUTCDATETIME(), @position int = 0,
            @resource nvarchar(255), @result int, @remaining int, @count int;
        DECLARE @locks TABLE (position int PRIMARY KEY, resource nvarchar(255));
        INSERT INTO @locks SELECT CONVERT(int, [key]), value FROM OPENJSON(@keys);
        SET @count = (SELECT COUNT(*) FROM @locks);
        WHILE @position < @count
        BEGIN
            SET @remaining = @timeout - DATEDIFF(millisecond, @started, SYSUTCDATETIME());
            IF @remaining <= 0 BREAK;
            SELECT @resource = resource FROM @locks WHERE position = @position;
            EXEC @result = sys.sp_getapplock @Resource=@resource, @LockMode='Exclusive',
                @LockOwner='Transaction', @LockTimeout=@remaining;
            IF @result >= 0
                SET @position += 1;
            ELSE IF @result <> -1
            BEGIN
                SELECT @result;
                RETURN;
            END;
        END;
        SELECT @position;
        """;
}
