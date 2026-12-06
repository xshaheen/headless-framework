// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<SqlServerJobsCoordinationFixture>]
public sealed class SqlServerGenericCronClaimTests(SqlServerJobsCoordinationFixture fixture)
    : SqlServerGenericCronClaimTestsBase<SqlServerJobsCoordinationFixture>(fixture);

/// <summary>The SqlServer overrides of the shared suite, run on both the default and the retrying-strategy fixture.</summary>
public abstract class SqlServerGenericCronClaimTestsBase<TFixture>(TFixture fixture)
    : JobsGenericCronClaimConformanceTests<TFixture>(fixture)
    where TFixture : SqlServerJobsCoordinationFixture;
