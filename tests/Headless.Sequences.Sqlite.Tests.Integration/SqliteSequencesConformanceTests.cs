// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<SqliteSequencesFixture>]
public sealed class SqliteSequencesConformanceTests(SqliteSequencesFixture fixture)
    : SequencesConformanceTests<SqliteSequencesFixture>(fixture);
