// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Xml.Linq;
using Headless.Testing.Testcontainers;
using Headless.Testing.Tests;
using Microsoft.Data.SqlClient;

namespace Tests;

[Collection<SqlServerOwnershipFixture>]
public sealed class SqlServerQueryStoreTests(SqlServerOwnershipFixture fixture) : TestBase
{
    private const string _Table = "QueryStoreProbe";

    [Fact]
    public async Task should_capture_a_statement_with_its_parameter_declarations_and_plan()
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await _CreateTableAsync(connection);

        try
        {
            await SqlServerQueryStore.EnableAsync(connection, AbortToken);
            await _SelectAsync(connection, $"/* before-keyword */ SELECT [Id] FROM [dbo].[{_Table}] WHERE [Id] = @Id");
            await _SelectAsync(
                connection,
                $"SELECT /* after-keyword */ [Id] FROM [dbo].[{_Table}] WHERE [Id] > @Id ORDER BY [Id]"
            );

            var plans = await SqlServerQueryStore.ReadAsync(connection, $"[{_Table}]", AbortToken);

            plans.Should().HaveCount(2);
            plans
                .Should()
                .ContainSingle(plan => plan.QueryText.StartsWith("(@Id int)SELECT [Id]", StringComparison.Ordinal))
                .Which.QueryText.Should()
                .NotContain("before-keyword", "a comment before the first keyword is not part of the statement");
            plans.Should().ContainSingle(plan => plan.QueryText.Contains("after-keyword", StringComparison.Ordinal));
            plans.Select(plan => XDocument.Parse(plan.Plan).Root!.Name.LocalName).Should().AllBe("ShowPlanXML");
        }
        finally
        {
            await SqlServerQueryStore.DisableAsync(connection, CancellationToken.None);
        }
    }

    [Fact]
    public async Task should_start_each_capture_empty_and_turn_the_store_off_once_disabled()
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await _CreateTableAsync(connection);

        try
        {
            await SqlServerQueryStore.EnableAsync(connection, AbortToken);
            await _SelectAsync(connection, $"SELECT [Id] FROM [dbo].[{_Table}] WHERE [Id] = @Id");
            (await SqlServerQueryStore.ReadAsync(connection, $"[{_Table}]", AbortToken)).Should().ContainSingle();

            await SqlServerQueryStore.EnableAsync(connection, AbortToken);

            (await SqlServerQueryStore.ReadAsync(connection, $"[{_Table}]", AbortToken)).Should().BeEmpty();
        }
        finally
        {
            await SqlServerQueryStore.DisableAsync(connection, CancellationToken.None);
        }

        (await _DesiredStateAsync(connection)).Should().Be(0, "0 is OFF");

        // A teardown may disable a store that is already off.
        await SqlServerQueryStore.DisableAsync(connection, AbortToken);
        (await _DesiredStateAsync(connection)).Should().Be(0);
    }

    [Fact]
    public async Task should_capture_the_first_statement_run_after_the_store_is_turned_on()
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await _CreateTableAsync(connection);
        // A store just switched on records nothing for a moment. Without a wait, a few rounds in a hundred go unrecorded,
        // so enough rounds catch a missing wait on almost every run.
        const int rounds = 40;
        List<int> missed = [];

        try
        {
            for (var round = 0; round < rounds; round++)
            {
                await SqlServerQueryStore.DisableAsync(connection, AbortToken);
                await SqlServerQueryStore.EnableAsync(connection, AbortToken);
                var marker = $"first-after-enable-{round}";
                await _SelectAsync(connection, $"SELECT /* {marker} */ [Id] FROM [dbo].[{_Table}] WHERE [Id] = @Id");

                if ((await SqlServerQueryStore.ReadAsync(connection, marker, AbortToken)).Count == 0)
                {
                    missed.Add(round);
                }
            }
        }
        finally
        {
            await SqlServerQueryStore.DisableAsync(connection, CancellationToken.None);
        }

        missed.Should().BeEmpty("EnableAsync returns only once the store records statements");
    }

    [Fact]
    public async Task should_turn_the_store_back_off_when_the_readiness_wait_runs_out()
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);

        // A zero budget expires once the store is on and before any probe is recorded, the failure a slow server hits.
        var enable = async () => await SqlServerQueryStore.EnableAsync(connection, TimeSpan.Zero, AbortToken);

        await enable.Should().ThrowAsync<TimeoutException>();
        (await _DesiredStateAsync(connection)).Should().Be(0, "a failed enable must not leave the store capturing");
    }

    [Fact]
    public async Task should_surface_the_callers_cancellation_and_leave_the_store_off()
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        var enable = async () => await SqlServerQueryStore.EnableAsync(connection, cancelled.Token);

        await enable.Should().ThrowAsync<OperationCanceledException>();
        (await _DesiredStateAsync(connection)).Should().Be(0);
    }

    [Fact]
    public async Task should_surface_the_callers_cancellation_from_read_and_disable()
    {
        try
        {
            await using (var setup = new SqlConnection(fixture.ConnectionString))
            {
                await setup.OpenAsync(AbortToken);
                await _CreateTableAsync(setup);
                await SqlServerQueryStore.EnableAsync(setup, AbortToken);
                await _SelectAsync(setup, $"SELECT [Id] FROM [dbo].[{_Table}] WHERE [Id] = @Id");
            }

            // Trigger mid-flight cancellation so SqlClient reports cancellation as SqlException or
            // InvalidOperationException rather than short-circuiting.
            var sawReadCancellation = false;

            for (var delayMs = 1; delayMs <= 20 && !sawReadCancellation; delayMs++)
            {
                await using var readConn = new SqlConnection(fixture.ConnectionString);
                await readConn.OpenAsync(AbortToken);
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
                cts.CancelAfter(delayMs); // real-wait: mid-flight SqlClient cancellation must land while the server is executing

                try
                {
                    _ = await SqlServerQueryStore.ReadAsync(readConn, cancellationToken: cts.Token);
                }
                catch (OperationCanceledException)
                    when (cts.IsCancellationRequested && !AbortToken.IsCancellationRequested)
                {
                    sawReadCancellation = true;
                }
            }

            var sawDisableCancellation = false;

            for (var delayMs = 1; delayMs <= 20 && !sawDisableCancellation; delayMs++)
            {
                await using var disableConn = new SqlConnection(fixture.ConnectionString);
                await disableConn.OpenAsync(AbortToken);
                await SqlServerQueryStore.EnableAsync(disableConn, AbortToken);
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
                cts.CancelAfter(delayMs); // real-wait: mid-flight SqlClient cancellation must land while the server is executing

                try
                {
                    await SqlServerQueryStore.DisableAsync(disableConn, cts.Token);
                }
                catch (OperationCanceledException)
                    when (cts.IsCancellationRequested && !AbortToken.IsCancellationRequested)
                {
                    sawDisableCancellation = true;
                }
            }

            sawReadCancellation
                .Should()
                .BeTrue("cancelling ReadAsync mid-flight must throw OperationCanceledException");
            sawDisableCancellation
                .Should()
                .BeTrue("cancelling DisableAsync mid-flight must throw OperationCanceledException");
        }
        finally
        {
            await using var cleanup = new SqlConnection(fixture.ConnectionString);
            await cleanup.OpenAsync(CancellationToken.None);
            await SqlServerQueryStore.DisableAsync(cleanup, CancellationToken.None);
        }
    }

    private static async Task _CreateTableAsync(SqlConnection connection)
    {
        await using var command = new SqlCommand(
            $"""
            DROP TABLE IF EXISTS [dbo].[{_Table}];
            CREATE TABLE [dbo].[{_Table}] ([Id] int NOT NULL PRIMARY KEY);
            INSERT INTO [dbo].[{_Table}] ([Id]) VALUES (1), (2), (3);
            """,
            connection
        );
        await command.ExecuteNonQueryAsync(AbortToken);
    }

    private static async Task _SelectAsync(SqlConnection connection, string sql)
    {
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.Add(new SqlParameter("@Id", SqlDbType.Int) { Value = 1 });
        await using var reader = await command.ExecuteReaderAsync(AbortToken);

        while (await reader.ReadAsync(AbortToken)) { }
    }

    private static async Task<int> _DesiredStateAsync(SqlConnection connection)
    {
        await using var command = new SqlCommand(
            "SELECT CAST(desired_state AS int) FROM sys.database_query_store_options;",
            connection
        );

        return (int)(await command.ExecuteScalarAsync(AbortToken))!;
    }
}
