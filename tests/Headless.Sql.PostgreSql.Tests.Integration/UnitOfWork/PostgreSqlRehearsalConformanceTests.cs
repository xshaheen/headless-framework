// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Tests;

/// <summary>Runs the rehearsal suite against the PostgreSql overload that opens a connection per attempt.</summary>
[Collection<PostgreSqlUnitOfWorkFixture>]
public sealed class PostgreSqlRawRehearsalConformanceTests(PostgreSqlUnitOfWorkFixture fixture)
    : UnitOfWorkRehearsalConformanceTests(
        fixture,
        RehearsedRuns.Raw(
            async (factory, operation, cancellationToken) =>
            {
                await using var dataSource = NpgsqlDataSource.Create(fixture.ConnectionString);

                return await factory.RunAsync(
                    dataSource,
                    (unit, _, ct) => operation(unit, ct),
                    cancellationToken: cancellationToken
                );
            }
        )
    );

/// <summary>Runs the rehearsal suite against <c>RunAsync(DbContext, …)</c> over PostgreSql.</summary>
[Collection<PostgreSqlUnitOfWorkFixture>]
public sealed class PostgreSqlEntityFrameworkRehearsalConformanceTests(PostgreSqlUnitOfWorkFixture fixture)
    : UnitOfWorkRehearsalConformanceTests(
        fixture,
        RehearsedRuns.EntityFramework(options => options.UseNpgsql(fixture.ConnectionString))
    );
