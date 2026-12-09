// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the <c>RunAsync</c> conformance suite against the raw-ADO SQLite helper.</summary>
[Collection<SqliteUnitOfWorkFixture>]
public sealed class SqliteUnitOfWorkRunConformanceTests(SqliteUnitOfWorkFixture fixture)
    : UnitOfWorkRunConformanceTests<SqliteUnitOfWorkFixture>(fixture);
