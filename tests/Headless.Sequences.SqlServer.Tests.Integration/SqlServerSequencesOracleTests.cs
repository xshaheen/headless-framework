// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<SqlServerSequencesOracleCollection>]
public sealed class SqlServerSequencesOracleTests(SqlServerSequencesFixture fixture) : SequencesOracleTests
{
    protected override ISequencesFixture Fixture => fixture;
}
