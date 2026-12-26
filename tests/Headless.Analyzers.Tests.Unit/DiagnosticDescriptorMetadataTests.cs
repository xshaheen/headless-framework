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

    [Theory]
    [MemberData(nameof(DiagnosticIds))]
    public async Task should_read_text_from_resources_and_link_to_the_rule_row(string id)
    {
        var descriptor = _Descriptors().Single(item => string.Equals(item.Id, id, StringComparison.Ordinal));
        var anchor = id.ToLowerInvariant();
        var guidePath = id.StartsWith("HE", StringComparison.Ordinal)
            ? "docs/llms/api/minimal-api.md"
            : "docs/llms/core.md";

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
