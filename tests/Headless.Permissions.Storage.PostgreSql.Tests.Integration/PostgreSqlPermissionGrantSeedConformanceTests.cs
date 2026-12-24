// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<PostgreSqlPermissionsFixture>]
public sealed class PostgreSqlPermissionGrantSeedConformanceTests(PostgreSqlPermissionsFixture fixture)
    : PermissionGrantSeedConformanceTests<PostgreSqlPermissionsFixture>(fixture);
