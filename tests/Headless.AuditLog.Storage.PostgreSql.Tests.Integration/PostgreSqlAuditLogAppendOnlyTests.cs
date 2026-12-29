// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Transactions;
using Headless.AuditLog;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Npgsql;

namespace Tests;

[Collection<PostgreSqlAuditLogFixture>]
public sealed class PostgreSqlAuditLogAppendOnlyTests(PostgreSqlAuditLogFixture fixture) : TestBase
{
    private const string _Schema = "audit_log_pg_append_only";
    private static readonly DateTimeOffset _Expired = new(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset _Now = new(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("""UPDATE "{0}"."audit_log_entries" SET "action" = 'tampered';""")]
    [InlineData("""DELETE FROM "{0}"."audit_log_entries";""")]
    [InlineData("""TRUNCATE "{0}"."audit_log_entries";""")]
    public async Task should_refuse_changes_to_written_rows_when_append_only(string statement)
    {
        // given
        using var host = await _StartHostAsync(appendOnly: true);
        await PostgreSqlTestDatabase.SaveAsync(host, _Expired, "entity.created", AbortToken);

        // when
        var act = () =>
            PostgreSqlTestDatabase.ExecuteAsync(
                fixture.ConnectionString,
                string.Format(CultureInfo.InvariantCulture, statement, _Schema),
                AbortToken
            );

        // then
        var fault = (await act.Should().ThrowAsync<PostgresException>()).Which;
        fault.SqlState.Should().Be("42501");
        fault.SchemaName.Should().Be(_Schema);
        fault.TableName.Should().Be("audit_log_entries");
        (await PostgreSqlTestDatabase.CountRowsAsync(fixture.ConnectionString, _Schema, AbortToken)).Should().Be(1);
    }

    [Fact]
    public async Task should_purge_only_expired_rows_oldest_first_up_to_the_limit_and_keep_refusing_deletes_when_append_only()
    {
        // given
        using var host = await _StartHostAsync(appendOnly: true);
        await PostgreSqlTestDatabase.SaveAsync(host, _Expired, "expired.first", AbortToken);
        await PostgreSqlTestDatabase.SaveAsync(host, _Expired.AddMinutes(1), "expired.second", AbortToken);
        await PostgreSqlTestDatabase.SaveAsync(host, _Now, "recent", AbortToken);
        var retention = host.Services.GetRequiredService<IAuditLogRetention<object>>();

        // when
        var first = await retention.PurgeAsync(TimeSpan.FromDays(30), limit: 1, AbortToken);
        var second = await retention.PurgeAsync(TimeSpan.FromDays(30), limit: 10, AbortToken);
        var third = await retention.PurgeAsync(TimeSpan.FromDays(30), limit: 10, AbortToken);
        var deleteAfterPurge = () =>
            PostgreSqlTestDatabase.ExecuteAsync(
                fixture.ConnectionString,
                $"""DELETE FROM "{_Schema}"."audit_log_entries";""",
                AbortToken
            );

        // then
        first.Should().Be(1);
        second.Should().Be(1);
        third.Should().Be(0);
        await deleteAfterPurge.Should().ThrowAsync<PostgresException>();
        (await PostgreSqlTestDatabase.ActionsAsync(fixture.ConnectionString, _Schema, "audit_log_entries", AbortToken))
            .Should()
            .Equal("recent");
    }

    [Fact]
    public async Task should_create_no_trigger_and_still_purge_when_not_append_only()
    {
        // given
        using var host = await _StartHostAsync(appendOnly: false);
        await PostgreSqlTestDatabase.SaveAsync(host, _Expired, "expired", AbortToken);

        // when
        var deleted = await host
            .Services.GetRequiredService<IAuditLogRetention<object>>()
            .PurgeAsync(TimeSpan.FromDays(30), limit: 10, AbortToken);
        await PostgreSqlTestDatabase.SaveAsync(host, _Expired, "deletable", AbortToken);
        await PostgreSqlTestDatabase.ExecuteAsync(
            fixture.ConnectionString,
            $"""DELETE FROM "{_Schema}"."audit_log_entries";""",
            AbortToken
        );

        // then
        deleted.Should().Be(1);
        (await PostgreSqlTestDatabase.CountRowsAsync(fixture.ConnectionString, _Schema, AbortToken)).Should().Be(0);
    }

    [Fact]
    public async Task should_keep_a_purge_when_a_callers_transaction_scope_rolls_back()
    {
        // given
        using var host = await _StartHostAsync(appendOnly: true);
        await PostgreSqlTestDatabase.SaveAsync(host, _Expired, "expired", AbortToken);
        await PostgreSqlTestDatabase.SaveAsync(host, _Now, "recent", AbortToken);
        var retention = host.Services.GetRequiredService<IAuditLogRetention<object>>();

        // when
        using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            (await retention.PurgeAsync(TimeSpan.FromDays(30), limit: 10, AbortToken)).Should().Be(1);
        }

        // then
        (await PostgreSqlTestDatabase.ActionsAsync(fixture.ConnectionString, _Schema, "audit_log_entries", AbortToken))
            .Should()
            .Equal("recent");
    }

    [Fact]
    public async Task should_reject_a_non_positive_retention_or_limit()
    {
        // given
        using var host = PostgreSqlTestDatabase.CreateHost(fixture.ConnectionString, _Schema);
        var retention = host.Services.GetRequiredService<IAuditLogRetention<object>>();

        // when / then
        await FluentActions
            .Awaiting(() => retention.PurgeAsync(TimeSpan.Zero, limit: 1, AbortToken))
            .Should()
            .ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions
            .Awaiting(() => retention.PurgeAsync(TimeSpan.FromDays(1), limit: 0, AbortToken))
            .Should()
            .ThrowAsync<ArgumentOutOfRangeException>();
    }

    private Task<IHost> _StartHostAsync(bool appendOnly)
    {
        return PostgreSqlTestDatabase.StartHostAsync(
            fixture.ConnectionString,
            _Schema,
            configureStorage: options => options.AppendOnly = appendOnly,
            configureBuilder: builder => builder.Services.AddSingleton<TimeProvider>(new FakeTimeProvider(_Now)),
            cancellationToken: AbortToken
        );
    }
}
