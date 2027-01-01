// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;
using Microsoft.CodeAnalysis;

namespace Tests;

public sealed class JobCultureEmissionTests
{
    private const string _Prelude = """
        using System.Threading;
        using System.Threading.Tasks;
        using Headless.Jobs;
        using Headless.Primitives;

        namespace Billing;

        """;

    private const string _JobClass = """
        public sealed class CloseDay : IJob
        {
            public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
        }
        """;

    [Fact]
    public void should_emit_culture_and_ui_culture_when_declared_on_attribute()
    {
        // given
        var source = $$"""
            {{_Prelude}}
            [Job("billing.close-day", Cron = "0 0 * * * *", Culture = "fr-FR", UICulture = "ar-EG")]
            {{_JobClass}}
            """;

        // when
        var generated = _Generate(source);

        // then
        generated.Should().Contain("Culture = \"fr-FR\"").And.Contain("UICulture = \"ar-EG\"");
    }

    [Fact]
    public void should_emit_culture_alone_when_ui_culture_is_omitted()
    {
        // given
        var source = $$"""
            {{_Prelude}}
            [Job("billing.close-day", Cron = "0 0 * * * *", Culture = "de-DE")]
            {{_JobClass}}
            """;

        // when
        var generated = _Generate(source);

        // then
        generated.Should().Contain("Culture = \"de-DE\"").And.NotContain("UICulture =");
    }

    [Fact]
    public void should_emit_no_culture_when_attribute_omits_it()
    {
        // given
        var source = $$"""
            {{_Prelude}}
            [Job("billing.close-day", Cron = "0 0 * * * *")]
            {{_JobClass}}
            """;

        // when
        var generated = _Generate(source);

        // then
        generated.Should().NotContain("Culture =").And.NotContain("UICulture =");
    }

    private static string _Generate(string source)
    {
        var driver = JobGeneratorTestHelper.Run(source, out var diagnostics);
        diagnostics.Should().NotContain(diagnostic => diagnostic.Severity >= DiagnosticSeverity.Warning);

        return string.Join('\n', driver.GetRunResult().GeneratedTrees.Select(tree => tree.GetText().ToString()));
    }
}
