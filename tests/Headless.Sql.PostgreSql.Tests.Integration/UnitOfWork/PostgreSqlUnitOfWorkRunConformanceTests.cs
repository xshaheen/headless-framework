// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the <c>RunAsync</c> conformance suite against the raw-ADO PostgreSQL helper.</summary>
[Collection<PostgreSqlUnitOfWorkFixture>]
public sealed class PostgreSqlUnitOfWorkRunConformanceTests(PostgreSqlUnitOfWorkFixture fixture)
    : UnitOfWorkRunConformanceTests<PostgreSqlUnitOfWorkFixture>(fixture);
