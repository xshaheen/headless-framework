// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<PostgreSqlSequencesFixture>]
public sealed class PostgreSqlSequencesConformanceTests(PostgreSqlSequencesFixture fixture)
    : SequencesConformanceTests<PostgreSqlSequencesFixture>(fixture);
