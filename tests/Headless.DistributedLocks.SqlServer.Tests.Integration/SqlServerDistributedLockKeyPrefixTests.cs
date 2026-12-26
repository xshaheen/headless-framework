// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.DistributedLocks;

namespace Tests;

[Collection<SqlServerDistributedLockFixture>]
public sealed class SqlServerDistributedLockKeyPrefixTests(SqlServerDistributedLockFixture fixture)
    : DistributedLockKeyPrefixTestsBase
{
    protected override bool AppliesHostPrefix => false;

    protected override void UseProvider(HeadlessDistributedLocksSetupBuilder setup)
    {
        setup.UseSqlServer(options =>
        {
            options.ConnectionString = fixture.ConnectionString;
            // Fencing needs the fence sequence the schema runner creates, and no case here reads a token.
            options.EnableFencing = false;
        });
    }
}
