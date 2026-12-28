// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.EntityFrameworkCore;

namespace Tests;

/// <summary>Runs the returned-error suite against <c>RunAsync(NpgsqlConnection, …)</c>.</summary>
[Collection<PostgreSqlUnitOfWorkFixture>]
public sealed class PostgreSqlConnectionReturnedErrorConformanceTests(PostgreSqlUnitOfWorkFixture fixture)
    : UnitOfWorkReturnedErrorConformanceTests(new PostgreSqlConnectionReplayFixture(fixture));

/// <summary>Runs the returned-error suite against <c>RunAsync(NpgsqlDataSource, …)</c>, which replays.</summary>
[Collection<PostgreSqlUnitOfWorkFixture>]
public sealed class PostgreSqlDataSourceReturnedErrorConformanceTests(PostgreSqlUnitOfWorkFixture fixture)
    : UnitOfWorkReturnedErrorConformanceTests(new PostgreSqlDataSourceReplayFixture(fixture));

/// <summary>Runs the returned-error suite against <c>RunAsync(DbContext, …)</c> over Npgsql.</summary>
[Collection<PostgreSqlUnitOfWorkFixture>]
public sealed class PostgreSqlEntityFrameworkReturnedErrorConformanceTests(PostgreSqlUnitOfWorkFixture fixture)
    : UnitOfWorkReturnedErrorConformanceTests(
        new EntityFrameworkReplayFixture(
            fixture,
            options => options.UseNpgsql(fixture.ConnectionString),
            breakConnection: null
        )
    );

/// <summary>Runs the context-state suite over Npgsql.</summary>
[Collection<PostgreSqlUnitOfWorkFixture>]
public sealed class PostgreSqlEntityFrameworkRefusedContextConformanceTests(PostgreSqlUnitOfWorkFixture fixture)
    : EntityFrameworkReturnedErrorConformanceTests(fixture, options => options.UseNpgsql(fixture.ConnectionString));
