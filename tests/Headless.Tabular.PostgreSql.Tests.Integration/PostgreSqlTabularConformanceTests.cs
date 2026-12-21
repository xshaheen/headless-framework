// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Xunit;

namespace Tests;

[Collection<PostgreSqlTabularFixture>]
public sealed class PostgreSqlTabularConformanceTests(PostgreSqlTabularFixture fixture)
    : TabularImportConformanceTests<PostgreSqlTabularFixture>(fixture);
