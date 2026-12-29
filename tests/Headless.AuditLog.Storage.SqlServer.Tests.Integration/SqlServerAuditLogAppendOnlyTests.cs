// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Transactions;
using Headless.AuditLog;
using Headless.Testing.Tests;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

[Collection<SqlServerAuditLogFixture>]
public sealed class SqlServerAuditLogAppendOnlyTests(SqlServerAuditLogFixture fixture) : TestBase
{
    private const string _Schema = "audit_log_sql_append_only";
    private static readonly DateTimeOffset _Expired = new(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset _Now = new(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("UPDATE [{0}].[AuditLogEntries] SET [Action] = N'tampered';")]
    [InlineData("DELETE FROM [{0}].[AuditLogEntries];")]
    public async Task should_refuse_changes_to_written_rows_when_append_only(string statement)
    {
        // given
        using var host = await _StartHostAsync(appendOnly: true);
        await SqlServerTestDatabase.SaveAsync(host, _Expired, "entity.created", AbortToken);

        // when
        var act = () =>
            SqlServerTestDatabase.ExecuteAsync(
                fixture.ConnectionString,
                string.Format(CultureInfo.InvariantCulture, statement, _Schema),
                AbortToken
            );

        // then
        (await act.Should().ThrowAsync<SqlException>()).Which.Number.Should().Be(50000);
        (await SqlServerTestDatabase.CountRowsAsync(fixture.ConnectionString, _Schema, AbortToken)).Should().Be(1);
    }

    [Fact]
    public async Task should_purge_only_expired_rows_oldest_first_up_to_the_limit_and_keep_refusing_deletes_when_append_only()
    {
        // given
        using var host = await _StartHostAsync(appendOnly: true);
        await SqlServerTestDatabase.SaveAsync(host, _Expired, "expired.first", AbortToken);
        await SqlServerTestDatabase.SaveAsync(host, _Expired.AddMinutes(1), "expired.second", AbortToken);
        await SqlServerTestDatabase.SaveAsync(host, _Now, "recent", AbortToken);
        var retention = host.Services.GetRequiredService<IAuditLogRetention<object>>();

        // when
        var first = await retention.PurgeAsync(TimeSpan.FromDays(30), limit: 1, AbortToken);
        var second = await retention.PurgeAsync(TimeSpan.FromDays(30), limit: 10, AbortToken);
        var third = await retention.PurgeAsync(TimeSpan.FromDays(30), limit: 10, AbortToken);
        var deleteAfterPurge = () =>
            SqlServerTestDatabase.ExecuteAsync(
                fixture.ConnectionString,
                $"DELETE FROM [{_Schema}].[AuditLogEntries];",
                AbortToken
            );

        // then
        first.Should().Be(1);
        second.Should().Be(1);
        third.Should().Be(0);
        await deleteAfterPurge.Should().ThrowAsync<SqlException>();
        (await SqlServerTestDatabase.ActionsAsync(fixture.ConnectionString, _Schema, AbortToken))
            .Should()
            .Equal("recent");
    }

    [Fact]
    public async Task should_create_no_trigger_and_still_purge_when_not_append_only()
    {
        // given
        using var host = await _StartHostAsync(appendOnly: false);
        await SqlServerTestDatabase.SaveAsync(host, _Expired, "expired", AbortToken);

        // when
        var deleted = await host
            .Services.GetRequiredService<IAuditLogRetention<object>>()
            .PurgeAsync(TimeSpan.FromDays(30), limit: 10, AbortToken);
        await SqlServerTestDatabase.SaveAsync(host, _Expired, "deletable", AbortToken);
        await SqlServerTestDatabase.ExecuteAsync(
            fixture.ConnectionString,
            $"DELETE FROM [{_Schema}].[AuditLogEntries];",
            AbortToken
        );

        // then
        deleted.Should().Be(1);
        (await SqlServerTestDatabase.CountRowsAsync(fixture.ConnectionString, _Schema, AbortToken)).Should().Be(0);
    }

    [Fact]
    public async Task should_keep_a_purge_when_a_callers_transaction_scope_rolls_back()
    {
        // given
        using var host = await _StartHostAsync(appendOnly: true);
        await SqlServerTestDatabase.SaveAsync(host, _Expired, "expired", AbortToken);
        await SqlServerTestDatabase.SaveAsync(host, _Now, "recent", AbortToken);
        var retention = host.Services.GetRequiredService<IAuditLogRetention<object>>();

        // when
        using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            (await retention.PurgeAsync(TimeSpan.FromDays(30), limit: 10, AbortToken)).Should().Be(1);
        }

        // then
        (await SqlServerTestDatabase.ActionsAsync(fixture.ConnectionString, _Schema, AbortToken))
            .Should()
            .Equal("recent");
    }

    private Task<IHost> _StartHostAsync(bool appendOnly)
    {
        return SqlServerTestDatabase.StartHostAsync(
            fixture.ConnectionString,
            _Schema,
            configureStorage: options => options.AppendOnly = appendOnly,
            configureBuilder: builder => builder.Services.AddSingleton<TimeProvider>(new FakeTimeProvider(_Now)),
            cancellationToken: AbortToken
        );
    }
}
