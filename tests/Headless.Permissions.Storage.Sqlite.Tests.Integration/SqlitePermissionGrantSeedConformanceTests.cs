// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<SqlitePermissionsFixture>]
public sealed class SqlitePermissionGrantSeedConformanceTests(SqlitePermissionsFixture fixture)
    : PermissionGrantSeedConformanceTests<SqlitePermissionsFixture>(fixture);
