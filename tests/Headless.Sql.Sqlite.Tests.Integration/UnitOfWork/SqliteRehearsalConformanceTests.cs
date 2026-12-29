// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.UnitOfWork;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Tests;

/// <summary>Runs the rehearsal suite against the Sqlite overload that opens a connection per attempt.</summary>
[Collection<SqliteUnitOfWorkFixture>]
public sealed class SqliteRawRehearsalConformanceTests(SqliteUnitOfWorkFixture fixture)
    : UnitOfWorkRehearsalConformanceTests(
        fixture,
        RehearsedRuns.Raw(
            (factory, operation, cancellationToken) =>
                factory.RunAsync(
                    _ => ValueTask.FromResult(new SqliteConnection(fixture.ConnectionString)),
                    (unit, _, ct) => operation(unit, ct),
                    cancellationToken: cancellationToken
                )
        )
    );

/// <summary>Runs the rehearsal suite against <c>RunAsync(DbContext, …)</c> over Sqlite.</summary>
[Collection<SqliteUnitOfWorkFixture>]
public sealed class SqliteEntityFrameworkRehearsalConformanceTests(SqliteUnitOfWorkFixture fixture)
    : UnitOfWorkRehearsalConformanceTests(
        fixture,
        RehearsedRuns.EntityFramework(options => options.UseSqlite(fixture.ConnectionString))
    );
