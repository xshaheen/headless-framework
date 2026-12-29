// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Tests;

namespace Tests;

/// <summary>
/// Runs each section's code through the rule's generator or analyzer, so the guide cannot drift from it.
/// </summary>
public sealed class DiagnosticGuideSnippetTests : TestBase
{
    /// <summary>Rules that no source code triggers, whose section says so instead of showing code.</summary>
    private static readonly string[] _NoSource = ["HA023", "HF1000"];

    /// <summary>Rules about a missing package: the assemblies the wrong side builds without.</summary>
    private static readonly Dictionary<string, string[]> _MissingReferences = new(StringComparer.Ordinal)
    {
        ["HRESX013"] = ["Headless.Primitives", "Headless.Api.Abstractions", "Headless.Api"],
        ["HRESX015"] = ["Headless.Api.Abstractions", "Headless.Api"],
    };

    public static TheoryData<string> RulesWithCode =>
        [.. DiagnosticRules.ReleaseTrackedIds().Except(_NoSource, StringComparer.Ordinal)];

    [Theory]
    [MemberData(nameof(RulesWithCode))]
    public async Task should_report_only_the_rule_for_its_wrong_code(string id)
    {
        var wrong = DiagnosticGuide.Wrong(id);
        wrong.Should().NotBeEmpty($"the {id} section shows the code that causes it under '**Wrong**'");

        var result = await SnippetCompiler.BuildAsync(
            id,
            wrong,
            _MissingReferences.GetValueOrDefault(id, []),
            AbortToken
        );

        result.Diagnostics.Select(diagnostic => diagnostic.Id).Distinct(StringComparer.Ordinal).Should().Equal(id);
    }

    [Theory]
    [MemberData(nameof(RulesWithCode))]
    public async Task should_report_nothing_for_its_right_code(string id)
    {
        var right = DiagnosticGuide.Right(id);
        right.Should().NotBeEmpty($"the {id} section shows the fixed code under '**Right**'");

        var result = await SnippetCompiler.BuildAsync(id, right, withoutReferences: [], AbortToken);

        result.Diagnostics.Should().BeEmpty();
        result.CompileErrors.Should().BeEmpty();
    }

    [Fact]
    public void should_show_no_code_for_a_rule_that_no_source_triggers()
    {
        _NoSource.Should().OnlyContain(id => DiagnosticGuide.Wrong(id).Count == 0);
    }
}
