// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<PostgreSqlSequencesFixture>]
public sealed class PostgreSqlSequencesOracleTests(PostgreSqlSequencesFixture fixture) : SequencesOracleTests
{
    protected override ISequencesFixture Fixture => fixture;
}
