// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.EntityFrameworkCore;

namespace Tests;

/// <summary>Runs the mixed EF Core / raw-ADO join scenarios against SQL Server.</summary>
[Collection<SqlServerUnitOfWorkFixture>]
public sealed class SqlServerCrossProviderJoinTests(SqlServerUnitOfWorkFixture fixture)
    : UnitOfWorkCrossProviderJoinConformanceTests<SqlServerUnitOfWorkFixture>(
        fixture,
        options => options.UseSqlServer(fixture.ConnectionString)
    );
