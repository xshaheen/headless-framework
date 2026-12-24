// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<SqlServerMembershipOracleCollection>]
public sealed class SqlServerMembershipOracleTests(SqlServerMembershipFixture fixture)
    : MembershipOracleTests<SqlServerMembershipFixture>(fixture);
