// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the custom-schema conformance suite against SQLite.</summary>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqliteCustomSchemaTests(SqliteJobsCoordinationFixture fixture)
    : JobsCustomSchemaConformanceTests<SqliteJobsCoordinationFixture>(fixture);
