// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.EntityFrameworkCore;

namespace Tests;

/// <summary>Runs the EF Core conflict-replay conformance suite against <c>RunAsync(DbContext, …)</c> over Npgsql.</summary>
[Collection<PostgreSqlUnitOfWorkFixture>]
public sealed class PostgreSqlEntityFrameworkConflictReplayConformanceTests(PostgreSqlUnitOfWorkFixture fixture)
    : EntityFrameworkConflictReplayConformanceTests(
        new EntityFrameworkConflictReplayFixture(
            options => options.UseNpgsql(fixture.ConnectionString),
            "CREATE TABLE IF NOT EXISTS conflict_counters (id serial PRIMARY KEY, counter int NOT NULL, version int NOT NULL); DELETE FROM conflict_counters;",
            replaysDeadlock: true
        )
    );
