// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<SqliteSettingsFixture>]
public sealed class SqliteSettingsUnitOfWorkConformanceTests(SqliteSettingsFixture fixture)
    : SettingsUnitOfWorkConformanceTests<SqliteSettingsFixture>(fixture);
