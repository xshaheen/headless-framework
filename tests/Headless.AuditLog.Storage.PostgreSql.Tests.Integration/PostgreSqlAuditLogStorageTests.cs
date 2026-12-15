// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.AuditLog;
using Headless.Serializer;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests;

[Collection<PostgreSqlAuditLogFixture>]
public sealed class PostgreSqlAuditLogStorageTests(PostgreSqlAuditLogFixture fixture) : TestBase
{
    private const string _Schema = "audit_log_pg_raw";
    private static readonly DateTimeOffset _Timestamp = new(2026, 5, 24, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task should_initialize_table_and_round_trip_audit_entry_with_typed_json_values()
    {
        // given — PascalCase property names match ChangedFields, and enums are stored by name
        using var host = await _StartHostAsync();
        await using var scope = host.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IAuditLogStore>();
        var reader = scope.ServiceProvider.GetRequiredService<IReadAuditLog<object>>();

        // when
        await store.SaveAsync(
            [
                new AuditLogEntryData
                {
                    Action = "entity.updated",
                    ChangeType = AuditChangeType.Updated,
                    EntityType = "Order",
                    EntityId = "ORD-1",
                    TenantId = "tenant-1",
                    UserId = "user-1",
                    OldValues = new Dictionary<string, object?>(StringComparer.Ordinal) { ["TotalAmount"] = 10m },
                    NewValues = new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["TotalAmount"] = 12.5m,
                        ["Change"] = AuditChangeType.Deleted,
                    },
                    ChangedFields = ["TotalAmount"],
                    CreatedAt = _Timestamp,
                },
            ],
            savingContext: new object(),
            AbortToken
        );
        var entries = (
            await reader.QueryAsync(
                new() { Action = "entity.updated", TenantId = "tenant-1" },
                cancellationToken: AbortToken
            )
        ).Items;

        // then
        (await _TableExistsAsync("audit_log_entries"))
            .Should()
            .BeTrue();
        (await _JsonColumnTypeAsync("new_values")).Should().Be("jsonb");
        var entry = entries.Should().ContainSingle().Subject;
        entry.EntityId.Should().Be("ORD-1");
        var changed = entry.ChangedFields.Should().ContainSingle().Which;
        changed.Should().Be("TotalAmount");
        entry.NewValues![changed].Should().BeOfType<JsonElement>().Which.GetDecimal().Should().Be(12.5m);
        entry.OldValues![changed].Should().BeOfType<JsonElement>().Which.GetDecimal().Should().Be(10m);
        entry.NewValues["Change"].Should().BeOfType<JsonElement>().Which.GetString().Should().Be("deleted");
    }

    [Fact]
    public void should_leave_the_shared_json_serializer_to_the_host()
    {
        // given — the shared serializer carries the host's JSON options for caches and blob metadata
        using var host = PostgreSqlTestDatabase.CreateHost(fixture.ConnectionString, _Schema);

        // when / then
        host.Services.GetService<IJsonSerializer>().Should().BeNull();
    }

    [Fact]
    public async Task should_persist_all_entries_across_multiple_chunks_when_batch_exceeds_chunk_size()
    {
        // given — chunk size is 500 rows; 550 forces two chunks
        using var host = await _StartHostAsync();
        await using var scope = host.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IAuditLogStore>();
        var reader = scope.ServiceProvider.GetRequiredService<IReadAuditLog<object>>();

        const int totalEntries = 550;
        var entries = Enumerable
            .Range(0, totalEntries)
            .Select(i => new AuditLogEntryData
            {
                Action = "batch.write",
                ChangeType = AuditChangeType.Created,
                EntityType = "Order",
                EntityId = $"ORD-{i:D4}",
                TenantId = "tenant-batch",
                NewValues = new Dictionary<string, object?>(StringComparer.Ordinal) { ["index"] = i },
                CreatedAt = _Timestamp,
            })
            .ToArray();

        // when
        await store.SaveAsync(entries, savingContext: new object(), AbortToken);
        var roundTripped = (
            await reader.QueryAsync(
                new()
                {
                    Action = "batch.write",
                    TenantId = "tenant-batch",
                    Size = totalEntries + 10,
                },
                cancellationToken: AbortToken
            )
        ).Items;

        // then
        roundTripped.Should().HaveCount(totalEntries);
        roundTripped.Select(e => e.EntityId).Should().BeEquivalentTo(entries.Select(e => e.EntityId));
    }

    [Fact]
    public async Task should_reject_invalid_read_queries()
    {
        // given
        using var host = PostgreSqlTestDatabase.CreateHost(fixture.ConnectionString, _Schema);
        await using var scope = host.Services.CreateAsyncScope();
        var reader = scope.ServiceProvider.GetRequiredService<IReadAuditLog<object>>();

        // when / then
        await FluentActions
            .Awaiting(() => reader.QueryAsync(null!, cancellationToken: AbortToken))
            .Should()
            .ThrowAsync<ArgumentNullException>();
        await FluentActions
            .Awaiting(() => reader.QueryAsync(new() { Size = 0 }, cancellationToken: AbortToken))
            .Should()
            .ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions
            .Awaiting(() => reader.QueryAsync(new() { Size = -1 }, cancellationToken: AbortToken))
            .Should()
            .ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions
            .Awaiting(() =>
                reader.QueryAsync(
                    new() { Action = "order.created", ActionPrefix = "order." },
                    cancellationToken: AbortToken
                )
            )
            .Should()
            .ThrowAsync<ArgumentException>()
            .WithParameterName("query");
    }

    [Theory]
    [InlineData(AuditLogSortDirection.NewestFirst)]
    [InlineData(AuditLogSortDirection.OldestFirst)]
    public async Task should_walk_every_entry_exactly_once_across_pages_in_keyset_order(AuditLogSortDirection direction)
    {
        // given — pairs share a timestamp so the Id tie-break decides order at page boundaries, and timestamps
        // one microsecond apart catch any parameter binding that rounds the continuation position
        using var host = await _StartHostAsync();
        await using var scope = host.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IAuditLogStore>();
        var reader = scope.ServiceProvider.GetRequiredService<IReadAuditLog<object>>();
        var entries = Enumerable
            .Range(0, 7)
            .Select(i => new AuditLogEntryData
            {
                Action = "paging.test",
                EntityId = $"e{i}",
                TenantId = "tenant-paging",
                CreatedAt = _Timestamp.AddTicks(i / 2 * 10),
            })
            .ToArray();
        await store.SaveAsync(entries, savingContext: new object(), AbortToken);
        var single = await reader.QueryAsync(
            new() { TenantId = "tenant-paging", Direction = direction },
            cancellationToken: AbortToken
        );

        // when
        var walked = new List<AuditLogEntryData>();
        var pageSizes = new List<int>();
        string? token = null;

        do
        {
            var page = await reader.QueryAsync(
                new()
                {
                    TenantId = "tenant-paging",
                    Direction = direction,
                    Size = 3,
                    ContinuationToken = token,
                },
                cancellationToken: AbortToken
            );
            walked.AddRange(page.Items);
            pageSizes.Add(page.Items.Count);
            token = page.ContinuationToken;
        } while (token is not null && pageSizes.Count < 10);

        // then
        single.ContinuationToken.Should().BeNull();
        pageSizes.Should().Equal(3, 3, 1);
        walked.Select(e => e.EntityId).Should().Equal(single.Items.Select(e => e.EntityId));
        walked.Should().OnlyHaveUniqueItems(e => e.EntityId);
        walked.Select(e => e.CreatedAt).Should().BeEquivalentTo(entries.Select(e => e.CreatedAt));

        if (direction == AuditLogSortDirection.NewestFirst)
        {
            walked.Should().BeInDescendingOrder(e => e.CreatedAt);
        }
        else
        {
            walked.Should().BeInAscendingOrder(e => e.CreatedAt);
        }
    }

    [Fact]
    public async Task should_filter_by_account_and_correlation_ids()
    {
        // given
        using var host = await _StartHostAsync();
        await using var scope = host.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IAuditLogStore>();
        var reader = scope.ServiceProvider.GetRequiredService<IReadAuditLog<object>>();
        await store.SaveAsync(
            [
                new AuditLogEntryData
                {
                    Action = "filter.test",
                    EntityId = "match",
                    AccountId = "acc-1",
                    CorrelationId = "corr-1",
                    CreatedAt = _Timestamp,
                },
                new AuditLogEntryData
                {
                    Action = "filter.test",
                    EntityId = "other-account",
                    AccountId = "acc-2",
                    CorrelationId = "corr-1",
                    CreatedAt = _Timestamp,
                },
                new AuditLogEntryData
                {
                    Action = "filter.test",
                    EntityId = "other-correlation",
                    AccountId = "acc-1",
                    CorrelationId = "corr-2",
                    CreatedAt = _Timestamp,
                },
            ],
            savingContext: new object(),
            AbortToken
        );

        // when
        var byAccount = await reader.QueryAsync(new() { AccountId = "acc-1" }, cancellationToken: AbortToken);
        var byCorrelation = await reader.QueryAsync(new() { CorrelationId = "corr-1" }, cancellationToken: AbortToken);

        // then
        byAccount.Items.Select(e => e.EntityId).Should().BeEquivalentTo("match", "other-correlation");
        byCorrelation.Items.Select(e => e.EntityId).Should().BeEquivalentTo("match", "other-account");
    }

    [Fact]
    public async Task should_match_action_prefix_literally()
    {
        // given — each decoy matches the prefix only when its wildcard characters are left unescaped
        using var host = await _StartHostAsync();
        await using var scope = host.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IAuditLogStore>();
        var reader = scope.ServiceProvider.GetRequiredService<IReadAuditLog<object>>();
        string[] actions =
        [
            "order_created",
            "orderXcreated",
            "50%off.applied",
            "50Xoff.applied",
            "[draft].saved",
            "draft.saved",
            "a\\b.ran",
            "ab.ran",
        ];
        await store.SaveAsync(
            actions.Select(action => new AuditLogEntryData { Action = action, CreatedAt = _Timestamp }).ToArray(),
            savingContext: new object(),
            AbortToken
        );

        (string Prefix, string Expected)[] cases =
        [
            ("order_", "order_created"),
            ("50%", "50%off.applied"),
            ("[draft]", "[draft].saved"),
            ("a\\b", "a\\b.ran"),
        ];

        // when / then
        foreach (var (prefix, expectedAction) in cases)
        {
            var page = await reader.QueryAsync(new() { ActionPrefix = prefix }, cancellationToken: AbortToken);
            page.Items.Select(e => e.Action).Should().Equal(expectedAction);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_commit_an_explicit_event_with_its_timestamp_and_redacted_data(bool standalone)
    {
        // given
        using var host = await PostgreSqlTestDatabase.StartHostAsync(
            fixture.ConnectionString,
            _Schema,
            configureOptions: options => options.SensitiveDataKeys.Add("email"),
            cancellationToken: AbortToken
        );
        await using var scope = host.Services.CreateAsyncScope();
        var reader = scope.ServiceProvider.GetRequiredService<IReadAuditLog<object>>();
        var request = new AuditLogWriteRequest
        {
            Action = "authorization.forbidden",
            Success = false,
            CreatedAt = _Timestamp.ToOffset(TimeSpan.FromHours(3)),
            Data = new(StringComparer.Ordinal) { ["Email"] = "original" },
            Properties = new Dictionary<string, object?>(StringComparer.Ordinal) { ["reason"] = "internal" },
        };

        // when
        if (standalone)
        {
            await scope.ServiceProvider.GetRequiredService<IAuditLogWriter<object>>().WriteAsync(request, AbortToken);
        }
        else
        {
            await scope.ServiceProvider.GetRequiredService<IAuditLog<object>>().LogAsync(request, AbortToken);
        }

        var page = await reader.QueryAsync(new() { Action = "authorization.forbidden" }, cancellationToken: AbortToken);

        // then
        var entry = page.Items.Should().ContainSingle().Which;
        entry.Success.Should().BeFalse();
        entry.CreatedAt.Should().Be(_Timestamp);
        entry.CreatedAt.Offset.Should().Be(TimeSpan.Zero);
        entry.NewValues!.Should().ContainSingle();
        entry.NewValues["Email"].Should().BeOfType<JsonElement>().Which.GetString().Should().Be("***");
    }

    private Task<IHost> _StartHostAsync()
    {
        return PostgreSqlTestDatabase.StartHostAsync(fixture.ConnectionString, _Schema, cancellationToken: AbortToken);
    }

    private Task<bool> _TableExistsAsync(string tableName)
    {
        return PostgreSqlTestDatabase.ScalarAsync<bool>(
            fixture.ConnectionString,
            """
            SELECT EXISTS (
                SELECT 1
                FROM information_schema.tables
                WHERE table_schema = @schema AND table_name = @table
            )
            """,
            [("schema", _Schema), ("table", tableName)],
            AbortToken
        );
    }

    private Task<string> _JsonColumnTypeAsync(string columnName)
    {
        return PostgreSqlTestDatabase.ScalarAsync<string>(
            fixture.ConnectionString,
            """
            SELECT data_type
            FROM information_schema.columns
            WHERE table_schema = @schema AND table_name = 'audit_log_entries' AND column_name = @column
            """,
            [("schema", _Schema), ("column", columnName)],
            AbortToken
        );
    }
}
