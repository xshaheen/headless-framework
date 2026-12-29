// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.EntityFrameworkCore;

namespace Tests;

/// <summary>Runs the returned-error suite against <c>RunAsync(SqlConnection, …)</c>.</summary>
[Collection<SqlServerUnitOfWorkFixture>]
public sealed class SqlServerConnectionReturnedErrorConformanceTests(SqlServerUnitOfWorkFixture fixture)
    : UnitOfWorkReturnedErrorConformanceTests(new SqlServerConnectionReplayFixture(fixture));

/// <summary>Runs the returned-error suite against the connection-factory <c>RunAsync</c>, which replays.</summary>
[Collection<SqlServerUnitOfWorkFixture>]
public sealed class SqlServerConnectionFactoryReturnedErrorConformanceTests(SqlServerUnitOfWorkFixture fixture)
    : UnitOfWorkReturnedErrorConformanceTests(new SqlServerConnectionFactoryReplayFixture(fixture));

/// <summary>Runs the returned-error suite against <c>RunAsync(DbContext, …)</c> over SqlClient.</summary>
[Collection<SqlServerUnitOfWorkFixture>]
public sealed class SqlServerEntityFrameworkReturnedErrorConformanceTests(SqlServerUnitOfWorkFixture fixture)
    : UnitOfWorkReturnedErrorConformanceTests(
        new EntityFrameworkReplayFixture(
            fixture,
            options => options.UseSqlServer(fixture.ConnectionString),
            breakConnection: null
        )
    );

/// <summary>Runs the context-state suite over SqlClient.</summary>
[Collection<SqlServerUnitOfWorkFixture>]
public sealed class SqlServerEntityFrameworkRefusedContextConformanceTests(SqlServerUnitOfWorkFixture fixture)
    : EntityFrameworkReturnedErrorConformanceTests(fixture, options => options.UseSqlServer(fixture.ConnectionString));
