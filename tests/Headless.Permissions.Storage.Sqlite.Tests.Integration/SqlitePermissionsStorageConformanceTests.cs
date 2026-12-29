// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<SqlitePermissionsFixture>]
public sealed class SqlitePermissionsStorageConformanceTests(SqlitePermissionsFixture fixture)
    : PermissionsStorageConformanceTests<SqlitePermissionsFixture>(fixture);
