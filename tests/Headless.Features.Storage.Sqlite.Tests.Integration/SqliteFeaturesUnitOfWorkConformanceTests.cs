// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<SqliteFeaturesFixture>]
public sealed class SqliteFeaturesUnitOfWorkConformanceTests(SqliteFeaturesFixture fixture)
    : FeaturesUnitOfWorkConformanceTests<SqliteFeaturesFixture>(fixture);
