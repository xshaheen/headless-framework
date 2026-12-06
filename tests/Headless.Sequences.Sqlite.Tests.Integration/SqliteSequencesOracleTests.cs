// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<SqliteSequencesFixture>]
public sealed class SqliteSequencesOracleTests(SqliteSequencesFixture fixture) : SequencesOracleTests
{
    protected override ISequencesFixture Fixture => fixture;
}
