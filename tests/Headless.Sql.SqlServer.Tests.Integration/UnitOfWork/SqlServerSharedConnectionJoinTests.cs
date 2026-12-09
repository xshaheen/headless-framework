// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.EntityFrameworkCore;

namespace Tests;

/// <summary>Runs the shared-connection sibling <see cref="DbContext" /> join scenarios against SQL Server.</summary>
[Collection<SqlServerUnitOfWorkFixture>]
public sealed class SqlServerSharedConnectionJoinTests(SqlServerUnitOfWorkFixture fixture)
    : UnitOfWorkSharedConnectionJoinConformanceTests<SqlServerUnitOfWorkFixture>(
        fixture,
        options => options.UseSqlServer(fixture.ConnectionString),
        (builder, connection) => builder.UseSqlServer(connection)
    );
