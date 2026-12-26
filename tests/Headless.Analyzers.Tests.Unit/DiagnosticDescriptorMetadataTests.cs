// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Headless.Analyzers;
using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;

namespace Tests;

/// <summary>
/// Keeps every rule consistent: text comes from resources, and the help link points at the rule's own row in the guide of
/// its feature, which must exist. Release tracking of IDs and severities is enforced separately at build time.
/// </summary>
public sealed class DiagnosticDescriptorMetadataTests : TestBase
{
    private const string _HelpLinkBase = "https://github.com/xshaheen/headless-framework/blob/main/";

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

    [Theory]
    [MemberData(nameof(DiagnosticIds))]
    public async Task should_read_text_from_resources_and_link_to_the_rule_row(string id)
    {
        var descriptor = _Descriptors().Single(item => string.Equals(item.Id, id, StringComparison.Ordinal));
        var anchor = id.ToLowerInvariant();
        // The rules about endpoint groups are in the guide that explains the groups.
        var guidePath = id is "HE006" or "HE007" ? "docs/llms/api/minimal-api.md" : "docs/llms/core.md";

        LocalizableString[] texts = [descriptor.Title, descriptor.MessageFormat, descriptor.Description];
        texts.Should().AllBeOfType<LocalizableResourceString>();
        texts.Should().OnlyContain(text => text.ToString(CultureInfo.InvariantCulture).Length > 0);
        descriptor.IsEnabledByDefault.Should().BeTrue();
        descriptor.HelpLinkUri.Should().Be($"{_HelpLinkBase}{guidePath}#{anchor}");

        var guide = await File.ReadAllTextAsync(RepositoryFiles.FullPath(guidePath), AbortToken);
        guide.Should().Contain($"""<a id="{anchor}"></a>{id}""");
    }

    private static IEnumerable<DiagnosticDescriptor> _Descriptors() =>
        typeof(IgnoredResultAnalyzer)
            .Assembly.GetType("Headless.Analyzers.DiagnosticDescriptors", throwOnError: true)!
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Select(field => field.GetValue(null))
            .OfType<DiagnosticDescriptor>();
}
