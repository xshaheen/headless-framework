// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<PostgreSqlMembershipFixture>]
public sealed class PostgreSqlMembershipConformanceTests(PostgreSqlMembershipFixture fixture)
    : MembershipConformanceTests<PostgreSqlMembershipFixture>(fixture)
{
    protected override string ExpectedProviderName => "PostgreSql";
}
