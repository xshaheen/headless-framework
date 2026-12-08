// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// A joined <c>RunAsync(connection, …)</c> on SQLite. The driver runs every transaction it begins at the
/// read-committed and repeatable-read requests as serializable, so a join that asks for any level meets its owner
/// and the join-isolation refusal other engines raise never applies here.
/// </summary>
[Collection<SqliteUnitOfWorkFixture>]
public sealed class SqliteJoinIsolationTests(SqliteUnitOfWorkFixture fixture) : TestBase
{
    [Theory]
    [InlineData(IsolationLevel.Serializable)]
    [InlineData(IsolationLevel.RepeatableRead)]
    [InlineData(IsolationLevel.ReadCommitted)]
    public async Task should_join_at_any_requested_isolation_because_sqlite_runs_the_owner_serializable(
        IsolationLevel requested
    )
    {
        await fixture.ResetAsync(AbortToken);
        await using var provider = SqliteUnitOfWorkFixture.BuildProvider();
        var factory = provider.GetRequiredService<IUnitOfWorkFactory>();
        await using var connection = new SqliteConnection(fixture.ConnectionString);
        IsolationLevel? ownerIsolation = null;

        await factory.RunAsync(
            connection,
            async (owner, ct) =>
            {
                var transaction = (SqliteTransaction)((IRelationalUnitOfWorkResource)owner.Resource!).Transaction;
                ownerIsolation = transaction.IsolationLevel;

                await factory.RunAsync(
                    connection,
                    (_, joinedCt) =>
                        SqliteUnitOfWorkFixture.InsertProbeRowAsync(connection, transaction, "joined", joinedCt),
                    requested,
                    ct
                );
            },
            AbortToken
        );

        ownerIsolation.Should().Be(IsolationLevel.Serializable);
        (await fixture.CountProbeRowsAsync(AbortToken)).Should().Be(1);
    }
}
