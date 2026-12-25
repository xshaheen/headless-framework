// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Headless.Hosting;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;

namespace Tests.Options;

public sealed partial class KnownConfigurationSectionsTests : TestBase
{
    private static readonly HashSet<string> _Known = new(
        KnownConfigurationSections.Paths,
        StringComparer.OrdinalIgnoreCase
    );

    /// <summary>Sections a package reads without a schema, each with the reader that makes the schema impossible.</summary>
    private static readonly string[] _WithoutSchema =
    [
        "Headless:Captcha:ReCaptchaV3", // shares the schema definition of the v2 options
        "Headless:Dashboard:Contributions", // a list the dashboard reads by hand
        "Headless:Jobs:Jobs", // one entry per job name
        "Headless:Jobs:Retention",
        "Headless:Jobs:Storage",
        "Headless:Messaging:Consumers", // one entry per consumer name
        "Headless:Prefix", // one value
    ];

    [Fact]
    public void should_list_the_sections_in_order_and_once()
    {
        KnownConfigurationSections.Paths.Should().BeInAscendingOrder(StringComparer.Ordinal).And.OnlyHaveUniqueItems();
    }

    [Fact]
    public void should_list_every_section_a_schema_declares()
    {
        // given
        var declared = _ReadSchemas().SelectMany(schema => _FindSections(schema, prefix: "")).ToList();

        // when
        var missing = declared.Where(path => !_Known.Contains(path));

        // then
        declared.Should().NotBeEmpty();
        missing.Should().BeEmpty("KnownConfigurationSections needs one line for each section");
    }

    [Fact]
    public void should_list_no_section_that_a_schema_or_a_named_exception_does_not_declare()
    {
        // given
        var nodes = _ReadSchemas()
            .SelectMany(schema => _FindNodes(schema, prefix: ""))
            .Select(node => node.Path)
            .ToHashSet(StringComparer.Ordinal);

        // when
        var stale = KnownConfigurationSections.Paths.Where(path =>
            !nodes.Contains(path) && !_WithoutSchema.Contains(path, StringComparer.Ordinal)
        );

        // then
        stale.Should().BeEmpty();
        _WithoutSchema.Should().OnlyContain(path => _Known.Contains(path) && !nodes.Contains(path));
    }

    [Fact]
    public void should_list_what_passes_inside_an_unbound_section()
    {
        // given
        var sections = _ReadSchemas()
            .SelectMany(schema => _FindNodes(schema, prefix: ""))
            .Where(node => _Known.Contains(node.Path) && _LeadsToSection(node.Path));

        // when
        var passed = sections.SelectMany(section =>
            _HoldsNamedInstances(section.Node)
                ? [section.Path]
                : _GetChildren(section.Node, section.Path)
                    .Where(child =>
                        !_Known.Contains(child.Path) && !_LeadsToSection(child.Path) && _HasKeys(child.Node)
                    )
                    .Select(child => child.Path)
        );

        // then
        KnownConfigurationSections
            .PassedWhenUnbound.Should()
            .Equal(
                passed.Order(StringComparer.Ordinal),
                "an option with keys of its own would stop every host that does not bind its section"
            );
    }

    [Fact]
    public void should_list_every_section_a_guide_names()
    {
        // given
        var named = RepositoryFiles
            .Scan("docs/llms/**/*.md")
            .SelectMany(file => _SectionPath.Matches(File.ReadAllText(RepositoryFiles.FullPath(file))))
            .Select(match => match.Value.TrimEnd(':'))
            .Where(path => !_HttpClientName.IsMatch(path))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        // when
        var problems = named.SelectMany(path =>
            _Scan(new ConfigurationBuilder().AddInMemoryCollection([new(path, "value")]))
        );

        // then
        named.Should().NotBeEmpty();
        problems.Should().BeEmpty();
    }

    [Fact]
    public void should_accept_every_configuration_example_of_the_guides()
    {
        // given
        var examples = RepositoryFiles
            .Scan("docs/llms/**/*.md")
            .SelectMany(file => _JsonBlock.Matches(File.ReadAllText(RepositoryFiles.FullPath(file))))
            .Select(match => match.Groups["json"].Value)
            .Where(json => json.Contains("\"Headless\"", StringComparison.Ordinal))
            .ToList();

        // when
        var problems = examples.SelectMany(json =>
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));

            return _Scan(new ConfigurationBuilder().AddJsonStream(stream));
        });

        // then
        examples.Should().NotBeEmpty();
        problems.Should().BeEmpty();
    }

    /// <summary>The problems a host that binds no section reports.</summary>
    private static IReadOnlyCollection<string> _Scan(IConfigurationBuilder configuration)
    {
        return new UnknownConfigurationKeyScan(configuration.Build(), boundSections: []).Run();
    }

    private static bool _LeadsToSection(string path)
    {
        return _Known.Any(known => known.StartsWith($"{path}:", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>A schema describes the instances a section may hold under any name, and closes every other section.</summary>
    private static bool _HoldsNamedInstances(JsonElement section)
    {
        return section.TryGetProperty("additionalProperties", out var instance)
            && instance.ValueKind == JsonValueKind.Object;
    }

    /// <summary>Whether an option is a list or an object. An option that takes one value names the value's type.</summary>
    private static bool _HasKeys(JsonElement option)
    {
        return !option.TryGetProperty("type", out var type) || type.ToString() is "array" or "object";
    }

    private static List<JsonElement> _ReadSchemas()
    {
        return
        [
            .. RepositoryFiles
                .Scan("src/*/ConfigurationSchema.json")
                .Select(file =>
                    JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(RepositoryFiles.FullPath(file)))
                ),
        ];
    }

    /// <summary>
    /// The topmost nodes that close or open their keys with <c>additionalProperties</c>: the generator writes it on a
    /// section and leaves it off the nodes that only lead to one.
    /// </summary>
    private static IEnumerable<string> _FindSections(JsonElement node, string prefix)
    {
        if (prefix.Length > 0 && node.TryGetProperty("additionalProperties", out _))
        {
            // ProductionGuard is the one Headless section outside the root, so the root's list does not hold it.
            return prefix.StartsWith("Headless:", StringComparison.Ordinal) ? [prefix] : [];
        }

        return _GetChildren(node, prefix).SelectMany(child => _FindSections(child.Node, child.Path));
    }

    private static IEnumerable<(string Path, JsonElement Node)> _FindNodes(JsonElement node, string prefix)
    {
        return _GetChildren(node, prefix).SelectMany(child => _FindNodes(child.Node, child.Path).Prepend(child));
    }

    private static IEnumerable<(string Path, JsonElement Node)> _GetChildren(JsonElement node, string prefix)
    {
        return node.TryGetProperty("properties", out var properties)
            ? properties
                .EnumerateObject()
                .Select(property => (prefix.Length == 0 ? property.Name : $"{prefix}:{property.Name}", property.Value))
            : [];
    }

    // A placeholder such as {Provider} ends the match, so the path in front of it is what the list must hold.
    [GeneratedRegex(@"\bHeadless(:[A-Za-z0-9]+(?![A-Za-z0-9{}]))+", RegexOptions.ExplicitCapture, 1000)]
    private static partial Regex _SectionPath { get; }

    // The guides also name HTTP clients, which use the same separator.
    [GeneratedRegex(@"^Headless:(Apns|PaymobCashIn|PaymobCashOut|\w+Sms)(:|$)", RegexOptions.ExplicitCapture, 1000)]
    private static partial Regex _HttpClientName { get; }

    [GeneratedRegex(
        @"```jsonc?\s*\n(?<json>\s*\{.*?)```",
        RegexOptions.Singleline | RegexOptions.ExplicitCapture,
        1000
    )]
    private static partial Regex _JsonBlock { get; }
}
