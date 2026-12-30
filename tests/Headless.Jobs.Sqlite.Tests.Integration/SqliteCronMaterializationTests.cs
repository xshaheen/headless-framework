// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the cron materialization conformance suite against SQLite.</summary>
/// <remarks>
/// The other cases observe or fault the provider's commands, and Microsoft.Data.Sqlite publishes no command events.
/// </remarks>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqliteCronMaterializationTests(SqliteJobsCoordinationFixture fixture)
    : JobsCronMaterializationConformanceTests<SqliteJobsCoordinationFixture>(fixture)
{
    [Fact]
    public override Task missing_definition_rolls_back_and_leaves_inputs_unchanged() =>
        base.missing_definition_rolls_back_and_leaves_inputs_unchanged();
}
