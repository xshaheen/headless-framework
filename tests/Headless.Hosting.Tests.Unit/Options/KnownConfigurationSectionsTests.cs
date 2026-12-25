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
        var unknown = named.Where(path => !_IsKnown(path));

        // then
        named.Should().NotBeEmpty();
        unknown.Should().BeEmpty();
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

            return new UnknownConfigurationKeyScan(
                new ConfigurationBuilder().AddJsonStream(stream).Build(),
                boundSections: []
            ).Run();
        });

        // then
        examples.Should().NotBeEmpty();
        problems.Should().BeEmpty();
    }

    /// <summary>Whether a path is a section, the parent of one, or a key below one.</summary>
    private static bool _IsKnown(string path)
    {
        if (_Known.Any(known => known.StartsWith($"{path}:", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        for (var current = path; current is not null; current = ConfigurationPath.GetParentPath(current))
        {
            if (_Known.Contains(current))
            {
                return true;
            }
        }

        return string.Equals(path, KnownConfigurationSections.Root, StringComparison.Ordinal);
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

    private static IEnumerable<string> _FindNodes(JsonElement node, string prefix)
    {
        return _GetChildren(node, prefix).SelectMany(child => _FindNodes(child.Node, child.Path).Prepend(child.Path));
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
