// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Fencing;
using Headless.Sql;
using Headless.Sql.SqlServer;
using Microsoft.Data.SqlClient;

namespace Tests;

/// <summary>The fenced-row conformance suite on SQL Server with read committed snapshot isolation off.</summary>
[Collection<SqlServerFencingFixture>]
public sealed class SqlServerFencedRowsConformanceTests(SqlServerFencingFixture fixture)
    : FencedRowsConformanceTests<SqlServerFencingFixture>(fixture)
{
    private readonly SqlServerFencingFixture _fixture = fixture;

    [Fact]
    public override Task should_skip_a_row_another_transaction_claimed_without_waiting_for_it()
    {
        return base.should_skip_a_row_another_transaction_claimed_without_waiting_for_it();
    }

    [Fact]
    public async Task should_grant_a_string_keyed_row_under_forceseek_and_refuse_an_unindexed_key_with_8622()
    {
        var tableName = $"string_work_items_{Guid.NewGuid():N}";
        await _fixture.ExecuteAsync(
            $"""
            CREATE TABLE [dbo].[{tableName}] (
                [id] nvarchar(450) COLLATE Latin1_General_100_BIN2 NOT NULL PRIMARY KEY,
                [code] nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
                [lease_generation] bigint NOT NULL DEFAULT 0,
                [lease_state] smallint NOT NULL DEFAULT 0,
                [lease_expires_at] datetimeoffset(7) NULL,
                [lease_holder] nvarchar(200) NULL,
                [lease_takeover_count] int NOT NULL DEFAULT 0
            );
            INSERT INTO [dbo].[{tableName}] ([id], [code]) VALUES (N'item-sized', N'code-1'), (N'item-unsized', N'code-2');
            """,
            AbortToken
        );

        var sizedTable = FencedRowTable<string>.Create(
            SqlServerDialect.Instance,
            "dbo",
            tableName,
            FencedRowKey<string>.Scalar("id", SqlColumnType.KeyText(450))
        );
        var unsizedTable = FencedRowTable<string>.Create(
            SqlServerDialect.Instance,
            "dbo",
            tableName,
            FencedRowKey<string>.Scalar("id", SqlColumnType.Text(-1))
        );
        var unindexedTable = FencedRowTable<string>.Create(
            SqlServerDialect.Instance,
            "dbo",
            tableName,
            FencedRowKey<string>.Scalar("code", SqlColumnType.KeyText(64))
        );

        await using var connection = _fixture.CreateConnection();
        await connection.OpenAsync(AbortToken);

        var sizedGrant = await FencedRows.GrantAsync(
            sizedTable,
            connection,
            transaction: null,
            "item-sized",
            TimeSpan.FromMinutes(1),
            new LeaseGrantOptions(),
            AbortToken
        );
        var unsizedGrant = await FencedRows.GrantAsync(
            unsizedTable,
            connection,
            transaction: null,
            "item-unsized",
            TimeSpan.FromMinutes(1),
            new LeaseGrantOptions(),
            AbortToken
        );

        sizedGrant.Should().NotBeNull();
        sizedGrant!.IsAcquired.Should().BeTrue();
        unsizedGrant.Should().NotBeNull();
        unsizedGrant!.IsAcquired.Should().BeTrue();

        var unindexedAct = async () =>
            await FencedRows.GrantAsync(
                unindexedTable,
                connection,
                transaction: null,
                "code-1",
                TimeSpan.FromMinutes(1),
                new LeaseGrantOptions(),
                AbortToken
            );

        (await unindexedAct.Should().ThrowAsync<SqlException>()).Which.Number.Should().Be(8622);
    }
}
