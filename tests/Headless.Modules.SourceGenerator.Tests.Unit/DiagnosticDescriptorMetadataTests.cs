// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Headless.Modules.SourceGenerator;
using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;

namespace Tests;

/// <summary>
/// Keeps every generator rule consistent: text comes from resources, and the help link points at the rule's own row in
/// the guide of its feature, which must exist. Release tracking of IDs and severities is enforced separately at build time.
/// </summary>
public sealed class DiagnosticDescriptorMetadataTests : TestBase
{
    private const string _Guides = "https://github.com/xshaheen/headless-framework/blob/main/";

    public static TheoryData<string> DiagnosticIds => [.. _Descriptors().Select(descriptor => descriptor.Id)];

    [Theory]
    [MemberData(nameof(DiagnosticIds))]
    public void should_read_title_and_message_from_resources(string id)
    {
        var descriptor = _Descriptor(id);

        descriptor.Title.Should().BeOfType<LocalizableResourceString>();
        descriptor.MessageFormat.Should().BeOfType<LocalizableResourceString>();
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
        descriptor.Category.Should().Be("Headless.Modules.SourceGenerator");
        descriptor.IsEnabledByDefault.Should().BeTrue();
    }

    [Theory]
    [MemberData(nameof(DiagnosticIds))]
    public async Task should_link_to_the_rule_row_in_the_guide_of_its_feature(string id)
    {
        var anchor = id.ToLowerInvariant();
        var guide = id switch
        {
            "HA001" or "HA002" => "docs/llms/core.md",
            "HA003" or "HA004" or "HA005" or "HA006" => "docs/llms/mediator.md",
            _ => "docs/llms/api/minimal-api.md",
        };

        _Descriptor(id).HelpLinkUri.Should().Be($"{_Guides}{guide}#{anchor}");
        (await File.ReadAllTextAsync(RepositoryFiles.FullPath(guide), AbortToken))
            .Should()
            .Contain($"""<a id="{anchor}"></a>{id}""");
    }

    private static DiagnosticDescriptor _Descriptor(string id) =>
        _Descriptors().Single(descriptor => string.Equals(descriptor.Id, id, StringComparison.Ordinal));

    private static IEnumerable<DiagnosticDescriptor> _Descriptors() =>
        typeof(DiagnosticDescriptors)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Select(field => field.GetValue(null))
            .OfType<DiagnosticDescriptor>();
}
