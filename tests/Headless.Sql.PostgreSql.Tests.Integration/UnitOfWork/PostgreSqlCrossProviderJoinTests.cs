// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.EntityFrameworkCore;

namespace Tests;

/// <summary>Runs the mixed EF Core / raw-ADO join scenarios against PostgreSQL.</summary>
[Collection<PostgreSqlUnitOfWorkFixture>]
public sealed class PostgreSqlCrossProviderJoinTests(PostgreSqlUnitOfWorkFixture fixture)
    : UnitOfWorkCrossProviderJoinConformanceTests<PostgreSqlUnitOfWorkFixture>(
        fixture,
        options => options.UseNpgsql(fixture.ConnectionString)
    )
{
    protected override bool SupportsMidTransactionCount => true;
}
