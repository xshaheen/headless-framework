// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<PostgreSqlMembershipOracleCollection>]
public sealed class PostgreSqlMembershipOracleTests(PostgreSqlMembershipFixture fixture)
    : MembershipOracleTests<PostgreSqlMembershipFixture>(fixture);
