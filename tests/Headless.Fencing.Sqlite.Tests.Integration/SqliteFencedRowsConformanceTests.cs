// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Microsoft.Data.Sqlite;

namespace Tests;

/// <summary>The fenced-row conformance suite on SQLite.</summary>
[Collection<SqliteFencingFixture>]
public sealed class SqliteFencedRowsConformanceTests(SqliteFencingFixture fixture)
    : FencedRowsConformanceTests<SqliteFencingFixture>(fixture)
{
    // SQLite's default begin takes the write lock, waiting under the connection's timeout instead of the command's; a
    // deferred begin leaves that wait to the first write.
    protected override Task<DbTransaction> BeginWaitingTransactionAsync(DbConnection connection) =>
        Task.FromResult<DbTransaction>(((SqliteConnection)connection).BeginTransaction(deferred: true));
}
