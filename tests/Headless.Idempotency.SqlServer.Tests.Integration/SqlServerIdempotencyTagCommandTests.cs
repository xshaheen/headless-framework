// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Diagnostics;
using Headless.Idempotency;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Data.SqlClient;

namespace Tests;

[Collection<SqlServerIdempotencyFixture>]
public sealed class SqlServerIdempotencyTagCommandTests(SqlServerIdempotencyFixture fixture) : TestBase
{
    [Fact]
    public async Task should_add_several_tags_in_a_single_insert_command()
    {
        // given
        await using var host = await fixture.CreateHostAsync(cancellationToken: AbortToken);
        var admitted = await host.Operations.AdmitAsync(
            $"hot-tags-{Guid.NewGuid():N}",
            IdempotencyFingerprint.Compute("hot-tags-request"),
            leaseDuration: TimeSpan.FromMinutes(5),
            retention: TimeSpan.FromHours(1),
            cancellationToken: AbortToken
        );
        IReadOnlyList<string> inserts = null!;

        await fixture.RunUnitAsync(
            host,
            async unit =>
            {
                // when
                var connection = ((IRelationalUnitOfWorkResource)unit.Resource!).Connection;
                using var recorder = new TagInsertRecorder((SqlConnection)connection);
                await unit.Idempotency.AddTagsAsync(admitted, ["order:1", "customer:2", "item:3"], AbortToken);
                inserts = recorder.Snapshot();
            },
            AbortToken
        );

        // then
        inserts.Should().ContainSingle("one command inserts every tag of the call");
    }

    [Fact]
    public async Task should_not_wait_for_a_unit_that_tags_the_neighbouring_record()
    {
        // given: two records whose keys are adjacent, in tables filled enough that SQL Server would rather read a
        // record's whole tag range than seek each tag, which on a near-empty table it does not
        await using var host = await fixture.CreateHostAsync(cancellationToken: AbortToken);
        var prefix = $"near-{Guid.NewGuid():N}";
        await fillAsync();
        var first = await admitAsync("y1");
        var second = await admitAsync("y2");

        // when: the first unit still holds its tag locks while the second one tags its own record
        await using var holder = await fixture.BeginUnitAsync(host, AbortToken);
        await holder.Unit.Idempotency.AddTagsAsync(first, [$"{prefix}:300a", $"{prefix}:300b"], AbortToken);
        await using var other = await fixture.BeginUnitAsync(host, AbortToken);
        var resource = (IRelationalUnitOfWorkResource)other.Unit.Resource!;

        await using (var command = resource.Connection.CreateCommand())
        {
            command.Transaction = resource.Transaction;
            command.CommandText = "SET LOCK_TIMEOUT 2000;";
            await command.ExecuteNonQueryAsync(AbortToken);
        }

        var act = async () =>
            await other.Unit.Idempotency.AddTagsAsync(second, [$"{prefix}:700a", $"{prefix}:700b"], AbortToken);

        // then
        await act.Should().NotThrowAsync("the two calls share neither a record nor a tag range");

        async Task fillAsync()
        {
            await using var connection = fixture.CreateConnection();
            await connection.OpenAsync(AbortToken);
            await using var command = (SqlCommand)connection.CreateCommand();
            command.CommandText = """
                INSERT INTO [headless].[IdempotencyRecords]
                    ([TenantId], [IdempotencyKey], [FingerprintAlgorithm], [Fingerprint], [RetentionUntil])
                SELECT N'', CONCAT(@prefix, N':seed', n), N'seed', 0x01, DATEADD(hour, 1, SYSDATETIMEOFFSET())
                FROM (
                    SELECT TOP (4000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) - 1 AS n
                    FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b
                ) AS numbers;

                INSERT INTO [headless].[IdempotencyRecordTags] ([TenantId], [IdempotencyKey], [Tag])
                SELECT N'', CONCAT(@prefix, N':seed', n / 5), CONCAT(@prefix, N':', n)
                FROM (
                    SELECT TOP (20000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) - 1 AS n
                    FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b
                ) AS numbers;

                UPDATE STATISTICS [headless].[IdempotencyRecordTags];

                -- Another test may have cached the insert's plan while the table was near empty.
                EXEC sp_recompile N'[headless].[IdempotencyRecordTags]';
                """;
            command.Parameters.AddWithValue("prefix", prefix);
            await command.ExecuteNonQueryAsync(AbortToken);
        }

        ValueTask<IdempotentAdmission> admitAsync(string suffix) =>
            host.Operations.AdmitAsync(
                $"{prefix}:{suffix}",
                IdempotencyFingerprint.Compute("near-tags-request"),
                leaseDuration: TimeSpan.FromMinutes(5),
                retention: TimeSpan.FromHours(1),
                cancellationToken: AbortToken
            );
    }

    /// <summary>Records the tag inserts one connection sends, from SqlClient's diagnostic events.</summary>
    private sealed class TagInsertRecorder
        : IObserver<DiagnosticListener>,
            IObserver<KeyValuePair<string, object?>>,
            IDisposable
    {
        private readonly SqlConnection _connection;
        private readonly ConcurrentQueue<string> _sent = new();
        private readonly ConcurrentBag<IDisposable> _subscriptions = [];
        private readonly IDisposable _allListeners;

        public TagInsertRecorder(SqlConnection connection)
        {
            _connection = connection;
            _allListeners = DiagnosticListener.AllListeners.Subscribe(this);
        }

        public IReadOnlyList<string> Snapshot() => [.. _sent];

        public void OnNext(DiagnosticListener value)
        {
            if (string.Equals(value.Name, "SqlClientDiagnosticListener", StringComparison.Ordinal))
            {
                _subscriptions.Add(value.Subscribe(this));
            }
        }

        public void OnNext(KeyValuePair<string, object?> value)
        {
            if (
                !string.Equals(value.Key, "Microsoft.Data.SqlClient.WriteCommandBefore", StringComparison.Ordinal)
                || value.Value is not IReadOnlyList<KeyValuePair<string, object>> payload
            )
            {
                return;
            }

            var command = payload.Select(static p => p.Value).OfType<SqlCommand>().FirstOrDefault();

            if (
                ReferenceEquals(command?.Connection, _connection)
                && command.CommandText.Contains("INSERT INTO", StringComparison.Ordinal)
                && command.CommandText.Contains("[IdempotencyRecordTags]", StringComparison.Ordinal)
            )
            {
                _sent.Enqueue(command.CommandText);
            }
        }

        public void OnCompleted() { }

        public void OnError(Exception error) { }

        public void Dispose()
        {
            _allListeners.Dispose();

            foreach (var subscription in _subscriptions)
            {
                subscription.Dispose();
            }
        }
    }
}
