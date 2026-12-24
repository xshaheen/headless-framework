// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<SqliteMembershipFixture>]
public sealed class SqliteMembershipConformanceTests(SqliteMembershipFixture fixture)
    : MembershipConformanceTests<SqliteMembershipFixture>(fixture)
{
    protected override string ExpectedProviderName => "Sqlite";
}
