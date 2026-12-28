// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.UnitOfWork;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Tests;

/// <summary>Runs the rehearsal suite against the SqlServer overload that opens a connection per attempt.</summary>
[Collection<SqlServerUnitOfWorkFixture>]
public sealed class SqlServerRawRehearsalConformanceTests(SqlServerUnitOfWorkFixture fixture)
    : UnitOfWorkRehearsalConformanceTests(
        fixture,
        RehearsedRuns.Raw(
            (factory, operation, cancellationToken) =>
                factory.RunAsync(
                    _ => ValueTask.FromResult(new SqlConnection(fixture.ConnectionString)),
                    (unit, _, ct) => operation(unit, ct),
                    cancellationToken: cancellationToken
                )
        )
    );

/// <summary>Runs the rehearsal suite against <c>RunAsync(DbContext, …)</c> over SqlServer.</summary>
[Collection<SqlServerUnitOfWorkFixture>]
public sealed class SqlServerEntityFrameworkRehearsalConformanceTests(SqlServerUnitOfWorkFixture fixture)
    : UnitOfWorkRehearsalConformanceTests(
        fixture,
        RehearsedRuns.EntityFramework(options => options.UseSqlServer(fixture.ConnectionString))
    );
