// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Headless.Testing.Tests;
using Headless.UnitOfWork.Analyzers;
using Microsoft.CodeAnalysis;

namespace Tests;

/// <summary>
/// Keeps every rule consistent: text comes from resources and the rule is a suggestion by default. Release tracking
/// of IDs and severities is enforced separately at build time.
/// </summary>
public sealed class DiagnosticDescriptorMetadataTests : TestBase
{
    public static TheoryData<string> DiagnosticIds => [.. _Descriptors().Select(descriptor => descriptor.Id)];

    [Fact]
    public void should_declare_exactly_the_shipped_rules()
    {
        // No rule covers sequences: a sequence name's configured mode, not the receiver, decides gap-free numbering.
        _Descriptors()
            .Select(descriptor => descriptor.Id)
            .Should()
            .BeEquivalentTo(["HF2001", "HF2002", "HF2003", "HF2004", "HF2005", "HF2006", "HF2008", "HF2010"]);
        new AutonomousReceiverAnalyzer()
            .SupportedDiagnostics.Concat(new TrackedContextAnalyzer().SupportedDiagnostics)
            .Select(descriptor => descriptor.Id)
            .Should()
            .BeEquivalentTo(_Descriptors().Select(descriptor => descriptor.Id));
    }

    [Theory]
    [MemberData(nameof(DiagnosticIds))]
    public void should_read_text_from_resources_and_default_to_a_suggestion(string id)
    {
        var descriptor = _Descriptor(id);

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
        descriptor.Category.Should().Be("Headless.UnitOfWork.Analyzers");
        descriptor.DefaultSeverity.Should().Be(DiagnosticSeverity.Info);
        descriptor.IsEnabledByDefault.Should().BeTrue();
    }

    private static DiagnosticDescriptor _Descriptor(string id) =>
        _Descriptors().Single(descriptor => string.Equals(descriptor.Id, id, StringComparison.Ordinal));

    private static IEnumerable<DiagnosticDescriptor> _Descriptors() =>
        typeof(AutonomousReceiverAnalyzer)
            .Assembly.GetType("Headless.UnitOfWork.Analyzers.DiagnosticDescriptors", throwOnError: true)!
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Select(field => field.GetValue(null))
            .OfType<DiagnosticDescriptor>();
}
