// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Headless.Analyzers;
using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Tests;

/// <summary>
/// Keeps every rule consistent: text comes from resources and severities match the contract. Release tracking of IDs
/// and severities is enforced separately at build time.
/// </summary>
public sealed class DiagnosticDescriptorMetadataTests : TestBase
{
    public static TheoryData<string> DiagnosticIds => [.. _Descriptors().Select(descriptor => descriptor.Id)];

    [Fact]
    public void should_report_every_ignored_outcome_as_an_error()
    {
        var descriptors = new IgnoredResultAnalyzer().SupportedDiagnostics;

        descriptors.Select(descriptor => descriptor.Id).Should().Equal("HF3001");
        descriptors.Should().OnlyContain(descriptor => descriptor.DefaultSeverity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void should_report_every_key_rule_as_an_error()
    {
        DiagnosticDescriptor[] descriptors =
        [
            .. new TypedKeyAnalyzer().SupportedDiagnostics,
            .. new KeyDeclarationAnalyzer().SupportedDiagnostics,
        ];

        descriptors.Select(descriptor => descriptor.Id).Should().Equal("HF3004", "HF3005", "HF3006");
        descriptors.Should().OnlyContain(descriptor => descriptor.DefaultSeverity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void should_report_a_hidden_block_failure_as_an_error()
    {
        var descriptor = new HiddenBlockFailureAnalyzer().SupportedDiagnostics.Should().ContainSingle().Subject;

        descriptor.Id.Should().Be("HF3003");
        descriptor.DefaultSeverity.Should().Be(DiagnosticSeverity.Error);
    }

    [Fact]
    public void should_report_a_raw_result_endpoint_as_an_error()
    {
        var descriptor = new RawResultEndpointAnalyzer().SupportedDiagnostics.Should().ContainSingle().Subject;

        descriptor.Id.Should().Be("HE004");
        descriptor.DefaultSeverity.Should().Be(DiagnosticSeverity.Error);
    }

    [Fact]
    public void should_report_a_lone_validation_rule_as_an_error()
    {
        var descriptor = new LoneValidationRuleAnalyzer().SupportedDiagnostics.Should().ContainSingle().Subject;

        descriptor.Id.Should().Be("HF3007");
        descriptor.DefaultSeverity.Should().Be(DiagnosticSeverity.Error);
    }

    [Fact]
    public void should_declare_exactly_the_unit_of_work_rules()
    {
        // No rule covers sequences: a sequence name's configured mode, not the receiver, decides gap-free numbering.
        string[] unitOfWorkIds =
        [
            "HF2001",
            "HF2002",
            "HF2003",
            "HF2004",
            "HF2005",
            "HF2006",
            "HF2007",
            "HF2008",
            "HF2009",
            "HF2010",
        ];

        _Descriptors().Select(descriptor => descriptor.Id).Should().Contain(unitOfWorkIds);
        new DiagnosticAnalyzer[]
        {
            new AutonomousReceiverAnalyzer(),
            new SendInsideBlockAnalyzer(),
            new EnqueueAfterBlockAnalyzer(),
            new TrackedContextAnalyzer(),
        }
            .SelectMany(analyzer => analyzer.SupportedDiagnostics)
            .Select(descriptor => descriptor.Id)
            .Should()
            .BeEquivalentTo(unitOfWorkIds);
    }

    [Theory]
    [MemberData(nameof(DiagnosticIds))]
    public void should_read_text_from_resources_and_use_expected_category_and_severity(string id)
    {
        var descriptor = _Descriptors().Single(item => string.Equals(item.Id, id, StringComparison.Ordinal));

        descriptor.Title.Should().BeOfType<LocalizableResourceString>();
        descriptor.MessageFormat.Should().BeOfType<LocalizableResourceString>();
        descriptor.Description.Should().BeOfType<LocalizableResourceString>();
        descriptor
            .Title.ToString(CultureInfo.InvariantCulture)
            .Should()
            .NotBeNullOrWhiteSpace()
            .And.NotEndWith("Title");
        descriptor
            .MessageFormat.ToString(CultureInfo.InvariantCulture)
            .Should()
            .NotBeNullOrWhiteSpace()
            .And.NotEndWith("Message");
        descriptor
            .Description.ToString(CultureInfo.InvariantCulture)
            .Should()
            .NotBeNullOrWhiteSpace()
            .And.NotEndWith("Description");
        descriptor.Category.Should().Be("Headless.Analyzers");
        // The tracked-context rule reads which path may run, so it warns; every other rule names a call that is there.
        descriptor
            .DefaultSeverity.Should()
            .Be(
                string.Equals(id, "HF2006", StringComparison.Ordinal)
                    ? DiagnosticSeverity.Warning
                    : DiagnosticSeverity.Error
            );
        descriptor.IsEnabledByDefault.Should().BeTrue();
    }

    private static IEnumerable<DiagnosticDescriptor> _Descriptors() =>
        typeof(IgnoredResultAnalyzer)
            .Assembly.GetType("Headless.Analyzers.DiagnosticDescriptors", throwOnError: true)!
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Select(field => field.GetValue(null))
            .OfType<DiagnosticDescriptor>();
}
