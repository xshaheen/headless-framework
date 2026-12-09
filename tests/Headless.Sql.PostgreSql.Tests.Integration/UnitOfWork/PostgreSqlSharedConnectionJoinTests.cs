// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.EntityFrameworkCore;

namespace Tests;

/// <summary>Runs the shared-connection sibling <see cref="DbContext" /> join scenarios against PostgreSQL.</summary>
[Collection<PostgreSqlUnitOfWorkFixture>]
public sealed class PostgreSqlSharedConnectionJoinTests(PostgreSqlUnitOfWorkFixture fixture)
    : UnitOfWorkSharedConnectionJoinConformanceTests<PostgreSqlUnitOfWorkFixture>(
        fixture,
        options => options.UseNpgsql(fixture.ConnectionString),
        (builder, connection) => builder.UseNpgsql(connection)
    )
{
    protected override bool SupportsMidTransactionCount => true;
}
