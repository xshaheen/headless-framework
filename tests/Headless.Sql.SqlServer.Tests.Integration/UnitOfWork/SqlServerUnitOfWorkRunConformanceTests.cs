// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the <c>RunAsync</c> conformance suite against the raw-ADO SQL Server helper.</summary>
[Collection<SqlServerUnitOfWorkFixture>]
public sealed class SqlServerUnitOfWorkRunConformanceTests(SqlServerUnitOfWorkFixture fixture)
    : UnitOfWorkRunConformanceTests<SqlServerUnitOfWorkFixture>(fixture);
