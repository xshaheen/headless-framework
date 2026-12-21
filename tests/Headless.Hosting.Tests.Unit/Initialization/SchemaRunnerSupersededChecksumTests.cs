// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting.Schema;
using Headless.Testing.Tests;

namespace Tests.Initialization;

/// <summary>
/// A step restored to its first released text after a release shipped an edited text: a database that recorded the
/// edited text's checksum still verifies, and nothing else does.
/// </summary>
public sealed class SchemaRunnerSupersededChecksumTests : TestBase
{
    private const string _Schema = "superseded";
    private const string _Released = "CREATE TABLE IF NOT EXISTS superseded_widgets (id INTEGER);";
    private const string _Edited = "CREATE TABLE IF NOT EXISTS superseded_widgets (id INTEGER, name TEXT);";

    private readonly SqliteSchemaDatabase _database = new();

    protected override ValueTask DisposeAsyncCore()
    {
        _database.Dispose();

        return base.DisposeAsyncCore();
    }

    [Fact]
    public async Task should_verify_and_apply_a_database_that_recorded_a_superseded_text_without_rerunning_the_step()
    {
        // given: a database a release with the edited text provisioned
        await _Runner(new SchemaStep("1", "Widgets", _Edited)).ApplyAsync(AbortToken);
        var restored = _Runner(
            new SchemaStep("1", "Widgets", _Released, [SchemaRunnerChecksum.ForSql(_Edited)]),
            new SchemaStep("2", "Repair widgets", "SELECT 1;")
        );

        // when
        var verified = await restored.VerifyAsync(AbortToken);
        var applied = await restored.RunAsync(SchemaRunnerMode.Apply, AbortToken);
        var verifiedAfter = await restored.RunAsync(SchemaRunnerMode.Verify, AbortToken);

        // then: only the repair step is missing, applying runs it alone, and the history then verifies clean
        verified
            .Should()
            .ContainSingle()
            .Which.Should()
            .Match<SchemaMismatch>(m => m.Kind == SchemaMismatchKind.Missing && m.Version == "2");
        applied.Should().BeEmpty();
        verifiedAfter.Should().BeEmpty();
    }

    [Fact]
    public async Task should_still_report_a_checksum_the_step_does_not_list()
    {
        // given: a database that recorded a text no release shipped
        await _Runner(new SchemaStep("1", "Widgets", "CREATE TABLE IF NOT EXISTS superseded_other (id INTEGER);"))
            .ApplyAsync(AbortToken);
        var restored = _Runner(new SchemaStep("1", "Widgets", _Released, [SchemaRunnerChecksum.ForSql(_Edited)]));

        // when
        var verify = () => restored.RunAsync(SchemaRunnerMode.Verify, AbortToken);

        // then
        (await verify.Should().ThrowAsync<SchemaRunnerException>())
            .Which.Mismatches.Should()
            .ContainSingle()
            .Which.Kind.Should()
            .Be(SchemaMismatchKind.Checksum);
    }

    [Fact]
    public void should_checksum_sql_as_its_step_does()
    {
        SchemaRunnerChecksum
            .ForSql("A;\r\nB;")
            .Should()
            .Be(SchemaRunnerChecksum.ForStep(new SchemaStep("1", "d", "A;\nB;")));
    }

    [Fact]
    public void should_default_to_no_superseded_checksums()
    {
        new SchemaStep("1", "d", "A;").SupersededChecksums.Should().BeEmpty();
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void should_reject_a_blank_superseded_checksum(string checksum)
    {
        var act = () => new SchemaStep("1", "d", "A;", [checksum]);

        act.Should().Throw<ArgumentException>().WithMessage("*superseded checksum*");
    }

    private SchemaRunner _Runner(params SchemaStep[] steps)
    {
        return new SchemaRunner([_database.Contribution("Widgets", _Schema, steps)], timeProvider: _database.Clock);
    }
}
