// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<SqliteSettingsFixture>]
public sealed class SqliteSettingsStorageConformanceTests(SqliteSettingsFixture fixture)
    : SettingsStorageConformanceTests<SqliteSettingsFixture>(fixture);
