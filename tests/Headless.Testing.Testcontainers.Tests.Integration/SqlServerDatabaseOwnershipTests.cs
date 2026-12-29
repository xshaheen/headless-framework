// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Testcontainers;
using Headless.Testing.Tests;
using Microsoft.Data.SqlClient;

namespace Tests;

[CollectionDefinition(DisableParallelization = true)]
public sealed class SqlServerOwnershipFixture : HeadlessSqlServerFixture, ICollectionFixture<SqlServerOwnershipFixture>;

[Collection<SqlServerOwnershipFixture>]
public sealed class SqlServerDatabaseOwnershipTests(SqlServerOwnershipFixture fixture) : TestBase
{
    [Fact]
    public async Task should_connect_to_a_database_of_the_fixtures_own()
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await using var command = new SqlCommand("SELECT DB_NAME();", connection);

        (await command.ExecuteScalarAsync(AbortToken)).Should().Be(fixture.DatabaseName);
        fixture.DatabaseName.Should().MatchRegex("^hf_[0-9a-f]{12}$");
    }

    [Fact]
    public async Task should_drop_every_owned_database_on_dispose_and_keep_the_others()
    {
        var other = await SqlServerDatabaseOwnership.CreateAsync(() => fixture.AdminConnectionString, AbortToken);
        var derived = TestDatabaseOwner.Derived(other.OwnerId, "extra");
        await other.CreateDatabaseAsync(derived, AbortToken);

        await other.DisposeAsync();

        var databases = await _DatabasesAsync();
        databases.Should().NotContain([other.OwnerId, derived]);
        databases.Should().Contain(fixture.DatabaseName);
    }

    [Fact]
    public async Task should_sweep_the_databases_of_an_owner_whose_process_is_gone()
    {
        // A database with the owner naming but no session holding its lock is what a killed run leaves behind.
        var orphan = TestDatabaseOwner.NewId();
        await _ExecuteAsync($"CREATE DATABASE [{orphan}]; CREATE DATABASE [{orphan}_extra];");

        var next = await SqlServerDatabaseOwnership.CreateAsync(() => fixture.AdminConnectionString, AbortToken);
        await next.DisposeAsync();

        var databases = await _DatabasesAsync();
        databases.Should().NotContain([orphan, orphan + "_extra"]);
        databases.Should().Contain(fixture.DatabaseName, "a live owner keeps its databases through another's sweep");
    }

    [Fact]
    public async Task should_refuse_a_database_name_that_another_owner_carries()
    {
        var act = () => fixture.CreateDatabaseAsync(TestDatabaseOwner.NewId(), AbortToken);

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task should_refuse_a_derived_database_name_with_an_unchecked_suffix()
    {
        var act = () => fixture.CreateDatabaseAsync($"{fixture.DatabaseName}_a'b", AbortToken);

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task should_continue_sweeping_and_creating_database_when_one_dead_owner_cannot_be_dropped()
    {
        var stuckOrphan = TestDatabaseOwner.NewId();
        var droppableOrphan = TestDatabaseOwner.NewId();

        await _ExecuteAsync($"CREATE DATABASE [{stuckOrphan}]; CREATE DATABASE [{droppableOrphan}];");

        // Hold the sole connection on a SINGLE_USER database so ALTER DATABASE ... SET SINGLE_USER fails (error 5064)
        // while master stays healthy for sweeping droppableOrphan and creating the new owner's database.
        await using var holder = new SqlConnection(
            new SqlConnectionStringBuilder(fixture.ConnectionStringFor(stuckOrphan)) { Pooling = false }.ToString()
        );
        await holder.OpenAsync(AbortToken);
        await using (
            var setSingleUser = new SqlCommand(
                $"ALTER DATABASE [{stuckOrphan}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;",
                holder
            )
        )
        {
            await setSingleUser.ExecuteNonQueryAsync(AbortToken);
        }

        try
        {
            var next = await SqlServerDatabaseOwnership.CreateAsync(() => fixture.AdminConnectionString, AbortToken);
            var created = next.OwnerId;

            try
            {
                var databases = await _DatabasesAsync();
                databases.Should().Contain(created);
                databases.Should().NotContain(droppableOrphan);
                databases.Should().Contain(stuckOrphan);
            }
            finally
            {
                await next.DisposeAsync();
            }
        }
        finally
        {
            await holder.DisposeAsync();
            await _ExecuteAsync(
                $"""
                IF DB_ID(N'{stuckOrphan}') IS NOT NULL
                BEGIN
                    ALTER DATABASE [{stuckOrphan}] SET MULTI_USER WITH ROLLBACK IMMEDIATE;
                    ALTER DATABASE [{stuckOrphan}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                    DROP DATABASE [{stuckOrphan}];
                END
                IF DB_ID(N'{droppableOrphan}') IS NOT NULL
                BEGIN
                    ALTER DATABASE [{droppableOrphan}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                    DROP DATABASE [{droppableOrphan}];
                END
                """
            );
        }
    }

    private async Task<List<string>> _DatabasesAsync()
    {
        await using var connection = new SqlConnection(fixture.AdminConnectionString);
        await connection.OpenAsync(AbortToken);
        await using var command = new SqlCommand("SELECT name FROM sys.databases;", connection);
        await using var reader = await command.ExecuteReaderAsync(AbortToken);

        var names = new List<string>();

        while (await reader.ReadAsync(AbortToken))
        {
            names.Add(reader.GetString(0));
        }

        return names;
    }

    private async Task _ExecuteAsync(string sql)
    {
        await using var connection = new SqlConnection(fixture.AdminConnectionString);
        await connection.OpenAsync(AbortToken);
#pragma warning disable CA2100 // False positive: the statements name only databases this test generated.
        await using var command = new SqlCommand(sql, connection);
#pragma warning restore CA2100
        await command.ExecuteNonQueryAsync(AbortToken);
    }
}
