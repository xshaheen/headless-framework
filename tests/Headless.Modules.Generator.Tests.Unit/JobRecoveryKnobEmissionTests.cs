// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;
using Microsoft.CodeAnalysis;

namespace Tests;

/// <summary>
/// The generator is the only route from a <c>[Job]</c> attribute to runtime, so a knob it does not emit does
/// not exist however carefully the rest of the chain carries it. These assert the emitted registration text directly
/// rather than through a snapshot, because the distinction that matters — omitted versus explicitly written — is a
/// single clause that a large snapshot makes easy to miss in review.
/// </summary>
public sealed class JobRecoveryKnobEmissionTests
{
    private const string _Prelude = """
        using System.Threading;
        using System.Threading.Tasks;
        using Headless.Jobs;
        using Headless.Primitives;

        namespace Demo;

        """;

    private const string _JobClass = """
        public sealed class KnobJob : IJob
        {
            public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
        }
        """;

    [Fact]
    public void should_emit_nothing_when_the_attribute_leaves_the_recovery_knobs_unset()
    {
        var generated = _Generate(
            $$"""
            {{_Prelude}}
                [Job("demo.unset", Cron = "0 * * * * *")]
            {{_JobClass}}
            """
        );

        generated
            .Should()
            .NotContain(
                "OnMissedRun",
                "an unset knob must fall through to the scheduler-wide default at creation; emitting a value would "
                    + "pin every definition to the framework default and make that setting unreachable"
            );
        generated.Should().NotContain("MissedRunGraceSeconds");
        generated.Should().NotContain("OnOverlap");
    }

    [Fact]
    public void should_emit_the_policy_when_the_attribute_sets_it()
    {
        var generated = _Generate(
            $$"""
            {{_Prelude}}
                [Job("demo.skip", Cron = "0 * * * * *", OnMissedRun = MissedRunPolicy.Skip)]
            {{_JobClass}}
            """
        );

        // Skip is ordinal 1; the generator emits the numeric value cast back to the enum.
        generated.Should().Contain("OnMissedRun = (global::Headless.Jobs.MissedRunPolicy)1");
        generated.Should().NotContain("MissedRunGraceSeconds", "only the knob that was written is emitted");
    }

    [Fact]
    public void should_emit_the_grace_when_the_attribute_sets_it()
    {
        var generated = _Generate(
            $$"""
            {{_Prelude}}
                [Job("demo.grace", Cron = "0 * * * * *", MissedRunGraceSeconds = 300)]
            {{_JobClass}}
            """
        );

        generated.Should().Contain("MissedRunGraceSeconds = 300");
        generated.Should().NotContain("OnMissedRun");
    }

    [Fact]
    public void should_emit_both_knobs_together()
    {
        var generated = _Generate(
            $$"""
            {{_Prelude}}
                [Job("demo.both", Cron = "0 * * * * *", OnMissedRun = MissedRunPolicy.Skip, MissedRunGraceSeconds = 120)]
            {{_JobClass}}
            """
        );

        generated.Should().Contain("OnMissedRun = (global::Headless.Jobs.MissedRunPolicy)1");
        generated.Should().Contain("MissedRunGraceSeconds = 120");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void should_report_undefined_policy_and_non_positive_grace_before_emission(int graceSeconds)
    {
        var driver = JobGeneratorTestHelper.Run(
            $$"""
            {{_Prelude}}
                [Job("demo.invalid", Cron = "0 * * * * *",
                    OnMissedRun = (MissedRunPolicy)999,
                    MissedRunGraceSeconds = {{graceSeconds}}
                )]
            {{_JobClass}}
            """
        );

        var diagnostics = driver.GetRunResult().Diagnostics;
        diagnostics.Should().Contain(x => x.Id == "HF020" && x.Severity == DiagnosticSeverity.Error);
        diagnostics.Should().Contain(x => x.Id == "HF021" && x.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void should_emit_the_overlap_policy_when_the_attribute_sets_it()
    {
        var generated = _Generate(
            $$"""
            {{_Prelude}}
                [Job("demo.overlap", Cron = "0 * * * * *", OnOverlap = CronOverlapPolicy.Skip)]
            {{_JobClass}}
            """
        );

        generated.Should().Contain("OnOverlap = (global::Headless.Jobs.CronOverlapPolicy)1");
        generated.Should().NotContain("OnMissedRun", "only the knob that was written is emitted");
    }

    [Fact]
    public void should_report_an_undefined_overlap_policy_before_emission()
    {
        var driver = JobGeneratorTestHelper.Run(
            $$"""
            {{_Prelude}}
                [Job("demo.invalid", Cron = "0 * * * * *", OnOverlap = (CronOverlapPolicy)999)]
            {{_JobClass}}
            """
        );

        driver
            .GetRunResult()
            .Diagnostics.Should()
            .Contain(x => x.Id == "HF022" && x.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void should_emit_nothing_for_execution_timeout_when_attribute_leaves_it_unset()
    {
        var generated = _Generate(
            $$"""
            {{_Prelude}}
                [Job("demo.timeout-unset")]
            {{_JobClass}}
            """
        );

        generated.Should().NotContain("ExecutionTimeout");
    }

    [Fact]
    public void should_emit_zero_execution_timeout_when_attribute_disables_it()
    {
        var generated = _Generate(
            $$"""
            {{_Prelude}}
                [Job("demo.timeout-off", TimeoutSeconds = 0)]
            {{_JobClass}}
            """
        );

        generated.Should().Contain("ExecutionTimeout = global::System.TimeSpan.Zero");
    }

    [Fact]
    public void should_emit_execution_timeout_in_seconds_when_attribute_sets_it()
    {
        var generated = _Generate(
            $$"""
            {{_Prelude}}
                [Job("demo.timeout-set", TimeoutSeconds = 45)]
            {{_JobClass}}
            """
        );

        generated.Should().Contain("ExecutionTimeout = global::System.TimeSpan.FromSeconds(45)");
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(-60)]
    [InlineData(2_592_001)]
    public void should_report_invalid_execution_timeout_before_emission(int timeoutSeconds)
    {
        var driver = JobGeneratorTestHelper.Run(
            $$"""
            {{_Prelude}}
                [Job("demo.timeout-invalid", TimeoutSeconds = {{timeoutSeconds}})]
            {{_JobClass}}
            """
        );

        driver
            .GetRunResult()
            .Diagnostics.Should()
            .Contain(x => x.Id == "HF024" && x.Severity == DiagnosticSeverity.Error);
    }

    private static string _Generate(string source)
    {
        var driver = JobGeneratorTestHelper.Run(source, out var diagnostics);

        diagnostics.Should().NotContain(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);

        return string.Join('\n', driver.GetRunResult().GeneratedTrees.Select(tree => tree.GetText().ToString()));
    }
}
