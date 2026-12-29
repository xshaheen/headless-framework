// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<SqliteFeaturesFixture>]
public sealed class SqliteFeaturesStorageConformanceTests(SqliteFeaturesFixture fixture)
    : FeaturesStorageConformanceTests<SqliteFeaturesFixture>(fixture);
