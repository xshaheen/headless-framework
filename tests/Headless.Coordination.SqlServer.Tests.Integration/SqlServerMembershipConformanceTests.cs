// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<SqlServerMembershipFixture>]
public sealed class SqlServerMembershipConformanceTests(SqlServerMembershipFixture fixture)
    : MembershipConformanceTests<SqlServerMembershipFixture>(fixture)
{
    protected override string ExpectedProviderName => "SqlServer";
}
