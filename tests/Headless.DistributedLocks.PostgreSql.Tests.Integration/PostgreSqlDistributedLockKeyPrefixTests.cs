// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.DistributedLocks;

namespace Tests;

[Collection<PostgreSqlDistributedLockFixture>]
public sealed class PostgreSqlDistributedLockKeyPrefixTests(PostgreSqlDistributedLockFixture fixture)
    : DistributedLockKeyPrefixTestsBase
{
    protected override bool AppliesHostPrefix => false;

    protected override void UseProvider(HeadlessDistributedLocksSetupBuilder setup)
    {
        setup.UsePostgreSql(fixture.ConnectionString);
    }
}
