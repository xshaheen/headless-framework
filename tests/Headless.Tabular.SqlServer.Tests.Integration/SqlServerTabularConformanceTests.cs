// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Xunit;

namespace Tests;

[Collection<SqlServerTabularFixture>]
public sealed class SqlServerTabularConformanceTests(SqlServerTabularFixture fixture)
    : TabularImportConformanceTests<SqlServerTabularFixture>(fixture);

[Collection<SqlServerRcsiTabularFixture>]
public sealed class SqlServerRcsiTabularConformanceTests(SqlServerRcsiTabularFixture fixture)
    : TabularImportConformanceTests<SqlServerRcsiTabularFixture>(fixture);
