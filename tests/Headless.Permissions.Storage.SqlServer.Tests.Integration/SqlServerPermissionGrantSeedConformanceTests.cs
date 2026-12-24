// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<SqlServerPermissionsFixture>]
public sealed class SqlServerPermissionGrantSeedConformanceTests(SqlServerPermissionsFixture fixture)
    : PermissionGrantSeedConformanceTests<SqlServerPermissionsFixture>(fixture);
