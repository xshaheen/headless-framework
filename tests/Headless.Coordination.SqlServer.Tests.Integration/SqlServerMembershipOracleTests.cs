// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<SqlServerMembershipFixture>]
public sealed class SqlServerMembershipOracleTests(SqlServerMembershipFixture fixture)
    : MembershipOracleTests<SqlServerMembershipFixture>(fixture);
