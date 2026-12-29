// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers.Binary;
using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Headless.Sql;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Headless.Jobs.Infrastructure;

internal static class JobsKeyLock
{
    /// <summary>How long one keyed write waits, in total, for every lock it asks for.</summary>
    internal static readonly TimeSpan DefaultLockTimeout = TimeSpan.FromSeconds(30);

    internal static Task AcquireAsync(
        DbContext context,
        JobKeyScope scope,
        JobKey key,
        CancellationToken cancellationToken
    ) => AcquireAsync(context, scope, key, DefaultLockTimeout, cancellationToken);

    internal static Task AcquireAsync(
        DbContext context,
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
        return _AcquireAsync(context, [identity], lockTimeout, cancellationToken);
    }

    /// <summary>
    /// Acquires the advisory lock for an idempotency reservation identity. Takes the raw canonical parts rather
    /// than <see cref="JobKey"/>/<see cref="JobKeyScope"/> because the composed identity exceeds their 200-unit
    /// name bound; length delimiters keep the parts unambiguous and the digest stays under the lock-key limit.
    /// </summary>
    internal static Task AcquireIdempotencyAsync(
        DbContext context,
        string scopeKey,
        string function,
        string contractVersion,
        string idempotencyKey,
        CancellationToken cancellationToken
    )
    {
        var identity = string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"jobs:idem:{scopeKey.Length}:{scopeKey}{function.Length}:{function}"
                + $"{contractVersion.Length}:{contractVersion}{idempotencyKey.Length}:{idempotencyKey}"
        );
        return _AcquireAsync(context, [identity], DefaultLockTimeout, cancellationToken);
    }

    /// <summary>
    /// Acquires the cluster-concurrency lock of each function, in the order given. Every caller passes the functions in
    /// ordinal order and takes these locks before any row lock, so two claims never wait on each other in a cycle.
    /// </summary>
    internal static Task AcquireClusterSlotsAsync(
        DbContext context,
        IReadOnlyList<string> functions,
        CancellationToken cancellationToken
    )
    {
        var identities = functions
            .Select(function => string.Create(CultureInfo.InvariantCulture, $"jobs:slots:{function.Length}:{function}"))
            .ToArray();
        return _AcquireAsync(context, identities, DefaultLockTimeout, cancellationToken);
    }

    /// <summary>
    /// Acquires transaction-owned advisory locks for workflow signal keys in stable ordinal order. Always call before
    /// acquiring any row locks so concurrent enqueues and signal deliveries cannot deadlock.
    /// </summary>
    internal static async Task AcquireSignalKeysAsync(
        DbContext context,
        IEnumerable<(string ScopeKey, string SignalName, string Occurrence)> keys,
        CancellationToken cancellationToken
    )
    {
        if (
            context.Database.ProviderName
            is not ("Npgsql.EntityFrameworkCore.PostgreSQL" or "Microsoft.EntityFrameworkCore.SqlServer")
        )
        {
            return;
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

        if (ordered.Length != 0)
        {
            await _AcquireAsync(context, ordered, DefaultLockTimeout, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Acquires a per-<c>(ScopeKey, SignalName)</c> Level-0a transaction advisory lock to serialize unmatched
    /// early-reply quota counting and insertion. Always acquire BEFORE the Level-0b single-key <c>jobs:sig</c> lock
    /// and before any row lock so multi-send units of work and multi-key enqueues (<c>jobs:sig</c> only) cannot form
    /// a lock cycle.
    /// </summary>
    internal static async Task AcquireSignalQuotaLockAsync(
        DbContext context,
        string scopeKey,
        string signalName,
        CancellationToken cancellationToken
    )
    {
        if (
            context.Database.ProviderName
            is not ("Npgsql.EntityFrameworkCore.PostgreSQL" or "Microsoft.EntityFrameworkCore.SqlServer")
        )
        {
            return;
        }

        var identity = string.Create(
            CultureInfo.InvariantCulture,
            $"jobs:sigcap:{scopeKey.Length}:{scopeKey}{signalName.Length}:{signalName}"
        );
        await _AcquireAsync(context, [identity], DefaultLockTimeout, cancellationToken).ConfigureAwait(false);
    }

    internal static Task AcquireRunsAsync(
        DbContext context,
        IEnumerable<Guid> runIds,
        CancellationToken cancellationToken
    ) => AcquireRunsAsync(context, runIds, DefaultLockTimeout, cancellationToken);

    internal static async Task AcquireRunsAsync(
        DbContext context,
        IEnumerable<Guid> runIds,
        TimeSpan lockTimeout,
        CancellationToken cancellationToken
    )
    {
        if (
            context.Database.ProviderName
            is not ("Npgsql.EntityFrameworkCore.PostgreSQL" or "Microsoft.EntityFrameworkCore.SqlServer")
        )
        {
            // These other backends cannot insert keyed rows, so their existing ordinary CRUD needs no key fence.
            return;
        }

        var identities = runIds.Distinct().Order().Select(id => "jobs:run:" + id.ToString("D")).ToArray();
        if (identities.Length != 0)
        {
            await _AcquireAsync(context, identities, lockTimeout, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task _AcquireAsync(
        DbContext context,
        string[] identities,
        TimeSpan lockTimeout,
        CancellationToken cancellationToken
    )
    {
        var digests = identities.Select(identity => SHA256.HashData(Encoding.UTF8.GetBytes(identity))).ToArray();
        await using var command = context.Database.GetDbConnection().CreateCommand();
        command.Transaction = context.Database.CurrentTransaction?.GetDbTransaction()
            ?? throw new InvalidOperationException("A transaction is required for a keyed Jobs write.");
        // The server bounds the whole batch; transport cancellation must not win an ordinary contention timeout.
        command.CommandTimeout = (int)Math.Ceiling(lockTimeout.TotalSeconds * 2);
        var parameter = command.CreateParameter();
        parameter.ParameterName = "@keys";
        var timeout = command.CreateParameter();
        timeout.ParameterName = "@timeout";
        timeout.DbType = DbType.Int32;
        // Milliseconds, so a budget below a second or with a fraction of one is honored as given.
        timeout.Value = (int)lockTimeout.TotalMilliseconds;
        command.Parameters.Add(timeout);
        if (
            string.Equals(
                context.Database.ProviderName,
                "Npgsql.EntityFrameworkCore.PostgreSQL",
                StringComparison.Ordinal
            )
        )
        {
            // Retry only the first unavailable lock, preserving the supplied order and already acquired prefix.
            // Try-locks return normally on contention, keeping the caller transaction and its settings intact.
            command.CommandText = """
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
            parameter.Value = digests.Select(digest => BinaryPrimitives.ReadInt64LittleEndian(digest)).ToArray();
        }
        else if (
            string.Equals(
                context.Database.ProviderName,
                "Microsoft.EntityFrameworkCore.SqlServer",
                StringComparison.Ordinal
            )
        )
        {
            // One JSON parameter avoids SQL Server's parameter limit for large bulk writes. A lock-timeout result (-1)
            // retries the same lock until the server clock spends the budget, because the engine's wait timer can
            // fire hundreds of milliseconds early (observed on Azure SQL Edge), which would end the wait short.
            command.CommandText = """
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
            parameter.DbType = DbType.String;
            // Only the fixed prefix and hexadecimal digits enter JSON, so no escaping or reflection is needed.
            parameter.Value =
                "[\""
                + string.Join("\",\"", digests.Select(digest => "jobs:key:" + Convert.ToHexStringLower(digest)))
                + "\"]";
        }
        else
        {
            throw new NotSupportedException("Keyed Jobs require PostgreSQL, SQL Server, or the in-memory provider.");
        }

        command.Parameters.Add(parameter);
        var result = await SqlCancellation
            .ObserveAsync(command.ExecuteScalarAsync(cancellationToken), cancellationToken)
            .ConfigureAwait(false);
        if (result is not int acquired || acquired != identities.Length)
        {
            if (result is int failure && failure < 0)
            {
                // SQL Server sys.sp_getapplock returns -3 without raising error 1205 when the waiter is chosen as a
                // deadlock victim; surface it as a transient deadlock DbException so retry loops replay the attempt.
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
    }
}
