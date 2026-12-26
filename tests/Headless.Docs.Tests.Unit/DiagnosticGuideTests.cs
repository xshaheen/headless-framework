// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;

namespace Tests;

/// <summary>Keeps the diagnostics guide and the shipped rules in step, so a new rule with no section fails.</summary>
public sealed class DiagnosticGuideTests : TestBase
{
    private const string _HelpLinkBase =
        "https://github.com/xshaheen/headless-framework/blob/main/docs/llms/diagnostics.md#";

    public static TheoryData<string> RuleIds => [.. DiagnosticRules.ReleaseTrackedIds()];

    [Fact]
    public void should_load_the_descriptor_of_every_release_tracked_rule()
    {
        // A rule from a new analyzer project fails here until this project references it.
        DiagnosticRules
            .Descriptors.Select(descriptor => descriptor.Id)
            .Should()
            .BeEquivalentTo(DiagnosticRules.ReleaseTrackedIds());
    }

    [Fact]
    public void should_have_no_section_for_a_rule_that_does_not_exist()
    {
        DiagnosticGuide.Sections.Keys.Should().BeSubsetOf(DiagnosticRules.ReleaseTrackedIds());
    }

    [Theory]
    [MemberData(nameof(RuleIds))]
    public void should_explain_every_rule_in_its_own_section(string id)
    {
        DiagnosticGuide.Sections.Should().ContainKey(id, $"{DiagnosticGuide.Path} needs a '## {id}' section");
        var descriptor = DiagnosticRules.Descriptors.Single(rule =>
            string.Equals(rule.Id, id, StringComparison.Ordinal)
        );

        DiagnosticGuide.Sections[id].Should().StartWith($"**{_Severity(descriptor)}.**").And.Contain("**Suppress:**");
    }

    [Theory]
    [MemberData(nameof(RuleIds))]
    public void should_point_the_help_link_at_the_rule_section(string id)
    {
        var descriptor = DiagnosticRules.Descriptors.Single(rule =>
            string.Equals(rule.Id, id, StringComparison.Ordinal)
        );

#pragma warning disable CA1308 // GitHub lowercases heading anchors.
        descriptor.HelpLinkUri.Should().Be(_HelpLinkBase + id.ToLowerInvariant());
#pragma warning restore CA1308
    }

    private static string _Severity(DiagnosticDescriptor descriptor) =>
        descriptor.DefaultSeverity switch
        {
            DiagnosticSeverity.Error => "Error",
            DiagnosticSeverity.Warning => "Warning",
            _ => "Info",
        };
}
