// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using System.Text.RegularExpressions;
using Headless.Analyzers;
using Headless.Generator.Primitives;
using Headless.Generator.Resources;
using Headless.Jobs.SourceGenerator;
using Headless.Messaging.SourceGenerator;
using Headless.Modules.SourceGenerator;
using Headless.UnitOfWork.Analyzers;
using Microsoft.CodeAnalysis;

namespace Tests;

/// <summary>Finds every diagnostic the framework ships, so no test depends on a hand-written list of rules.</summary>
internal static partial class DiagnosticRules
{
    private static readonly Assembly[] _AnalyzerAssemblies =
    [
        typeof(AppModuleGenerator).Assembly,
        typeof(RawResultEndpointAnalyzer).Assembly,
        typeof(JobsIncrementalSourceGenerator).Assembly,
        typeof(MessagingIncrementalSourceGenerator).Assembly,
        typeof(PrimitiveGenerator).Assembly,
        typeof(ResourceCatalogGenerator).Assembly,
        typeof(AutonomousReceiverAnalyzer).Assembly,
    ];

    /// <summary>The descriptors declared by the analyzer assemblies this project references.</summary>
    public static IReadOnlyList<DiagnosticDescriptor> Descriptors { get; } =
    [
        .. _AnalyzerAssemblies
            .SelectMany(assembly => assembly.GetTypes())
            .SelectMany(type =>
                type.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
                    .Where(field => field.FieldType == typeof(DiagnosticDescriptor))
                    .Select(field => (DiagnosticDescriptor)field.GetValue(null)!)
            )
            .OrderBy(descriptor => descriptor.Id, StringComparer.Ordinal),
    ];

    /// <summary>
    /// The rule IDs that every analyzer project under <c>src/</c> records as released or about to be released. Roslyn's
    /// release tracking fails a build whose descriptor is missing from these files, so they cover projects this test
    /// does not reference yet.
    /// </summary>
    public static IReadOnlyList<string> ReleaseTrackedIds()
    {
        var added = new HashSet<string>(StringComparer.Ordinal);
        var removed = new HashSet<string>(StringComparer.Ordinal);

        foreach (var file in RepositoryFiles.Scan("src/*/AnalyzerReleases.*.md"))
        {
            var target = added;

            foreach (var line in File.ReadLines(RepositoryFiles.FullPath(file)))
            {
                if (line.StartsWith("###", StringComparison.Ordinal))
                {
                    target = line.Contains("Removed", StringComparison.Ordinal) ? removed : added;
                }
                else if (_ReleaseRow.Match(line) is { Success: true } row)
                {
                    target.Add(row.Groups["id"].Value);
                }
            }
        }

        return [.. added.Except(removed, StringComparer.Ordinal).Order(StringComparer.Ordinal)];
    }

    [GeneratedRegex(@"^(?<id>[A-Z]+\d+)\s*\|", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex _ReleaseRow { get; }
}
