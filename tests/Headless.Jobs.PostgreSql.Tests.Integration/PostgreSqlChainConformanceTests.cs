// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the typed-chain runtime conformance suite against Postgres.</summary>
[Collection<PostgreSqlJobsSchedulingCollection>]
public sealed class PostgreSqlChainConformanceTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsServerChainConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture);
