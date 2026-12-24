// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.EntityFrameworkCore;

namespace Tests;

/// <summary>Runs the EF Core conflict-replay conformance suite against <c>RunAsync(DbContext, …)</c> over Microsoft.Data.SqlClient.</summary>
[Collection<SqlServerUnitOfWorkFixture>]
public sealed class SqlServerEntityFrameworkConflictReplayConformanceTests(SqlServerUnitOfWorkFixture fixture)
    : EntityFrameworkConflictReplayConformanceTests(
        new EntityFrameworkConflictReplayFixture(
            options => options.UseSqlServer(fixture.ConnectionString),
            "IF OBJECT_ID('dbo.conflict_counters', 'U') IS NULL CREATE TABLE dbo.conflict_counters (id int IDENTITY PRIMARY KEY, counter int NOT NULL, version int NOT NULL); DELETE FROM dbo.conflict_counters;",
            replaysDeadlock: false
        )
    );
