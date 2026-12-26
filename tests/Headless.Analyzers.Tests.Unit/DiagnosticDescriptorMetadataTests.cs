// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Headless.Analyzers;
using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;

namespace Tests;

/// <summary>
/// Keeps every rule consistent: text comes from resources. Release tracking of IDs and severities is enforced separately
/// at build time.
/// </summary>
public sealed class DiagnosticDescriptorMetadataTests : TestBase
{
    public static TheoryData<string> DiagnosticIds => [.. _Descriptors().Select(descriptor => descriptor.Id)];

    [Fact]
    public void should_report_every_ignored_outcome_as_an_error()
    {
        var descriptors = new IgnoredResultAnalyzer().SupportedDiagnostics;

        descriptors.Select(descriptor => descriptor.Id).Should().Equal("HF3001", "HF3002");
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

    [Theory]
    [MemberData(nameof(DiagnosticIds))]
    public void should_read_text_from_resources(string id)
    {
        var descriptor = _Descriptors().Single(item => string.Equals(item.Id, id, StringComparison.Ordinal));

        LocalizableString[] texts = [descriptor.Title, descriptor.MessageFormat, descriptor.Description];
        texts.Should().AllBeOfType<LocalizableResourceString>();
        texts.Should().OnlyContain(text => text.ToString(CultureInfo.InvariantCulture).Length > 0);
        descriptor.IsEnabledByDefault.Should().BeTrue();
    }

    private static IEnumerable<DiagnosticDescriptor> _Descriptors() =>
        typeof(IgnoredResultAnalyzer)
            .Assembly.GetType("Headless.Analyzers.DiagnosticDescriptors", throwOnError: true)!
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Select(field => field.GetValue(null))
            .OfType<DiagnosticDescriptor>();
}
