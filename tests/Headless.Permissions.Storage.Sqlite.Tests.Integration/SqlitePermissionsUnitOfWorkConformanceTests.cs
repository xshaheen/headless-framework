// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<SqlitePermissionsFixture>]
public sealed class SqlitePermissionsUnitOfWorkConformanceTests(SqlitePermissionsFixture fixture)
    : PermissionsUnitOfWorkConformanceTests<SqlitePermissionsFixture>(fixture);
