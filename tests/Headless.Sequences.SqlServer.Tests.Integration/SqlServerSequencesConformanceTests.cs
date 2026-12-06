// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<SqlServerSequencesFixture>]
public sealed class SqlServerSequencesConformanceTests(SqlServerSequencesFixture fixture)
    : SequencesConformanceTests<SqlServerSequencesFixture>(fixture);
