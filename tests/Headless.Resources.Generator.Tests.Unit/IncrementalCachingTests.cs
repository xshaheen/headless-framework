// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Headless.Resources.Generator;
using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Tests.Helpers;

namespace Tests;

/// <summary>
/// Proves <see cref="ResourceCatalogGenerator"/> is truly incremental: unrelated C# edits reuse every tracked pipeline
/// step and no tracked step leaks symbols, syntax nodes, compilations, or locations.
/// </summary>
public sealed class IncrementalCachingTests : TestBase
{
    private const string _UnrelatedPath = "/proj/Unrelated.cs";

    private static readonly string[] _TrackedSteps =
    [
        "GlobalOptions",
        "CompilationEnv",
        "CatalogFiles",
        "PartialOverrides",
        "CatalogBuild",
        "ErrorLocalizers",
        "Diagnostics",
    ];

    private const string _EnJson = """
        {
          "name": "Order",
          "prefix": "order",
          "namespace": "CachingDemo",
          "errors": {
            "conflict": {
              "already_cancelled": "Order is already cancelled.",
              "limit": "Limit {@max} exceeded.",
              "@limit": {
                "params": { "@max": "int" }
              },
              "duplicate_reference": "Duplicate reference.",
              "@duplicate_reference": {
                "params": { "@existingOrderId": "Guid" }
              }
            }
          },
          "messages": {
            "cancelled": "Order cancelled."
          },
          "text": {
            "greeting": "Hello {name}!"
          }
        }
        """;

    private const string _ArJson = """
        {
          "errors": {
            "already_cancelled": "الطلب ملغى بالفعل.",
            "limit": "تم تجاوز الحد {@max}.",
            "duplicate_reference": "مرجع مكرر."
          },
          "messages": {
            "cancelled": "تم إلغاء الطلب."
          },
          "text": {
            "greeting": "مرحباً {name}!"
          }
        }
        """;

    [Fact]
    public void should_reuse_every_tracked_step_when_an_unrelated_csharp_file_changes()
    {
        var (driver, compilation, _) = _RunInitial();

        var tree = compilation.SyntaxTrees.Single(t =>
            string.Equals(t.FilePath, _UnrelatedPath, StringComparison.Ordinal)
        );
        var edited = compilation.ReplaceSyntaxTree(
            tree,
            tree.WithChangedText(SourceText.From("public sealed class Unrelated { public int Count; }"))
        );

        var result = driver.RunGenerators(edited, AbortToken).GetRunResult().Results.Single();
        result.Exception.Should().BeNull();

        IncrementalGeneratorAssertions.AssertStepsReused(result, _TrackedSteps);
        IncrementalGeneratorAssertions.AssertNoSymbolsOrSyntax(result, _TrackedSteps);
    }

    [Fact]
    public void should_regenerate_only_when_json_catalog_changes()
    {
        var (driver, compilation, enText) = _RunInitial();

        var updatedDriver = driver.ReplaceAdditionalText(
            enText,
            new ResourceGeneratorTestHarness.InMemoryAdditionalText(
                "/proj/Order.en.res.json",
                _EnJson.Replace("Order is already cancelled.", "Order was already cancelled.", StringComparison.Ordinal)
            )
        );

        var result = updatedDriver.RunGenerators(compilation, AbortToken).GetRunResult().Results.Single();
        result.Exception.Should().BeNull();

        IncrementalGeneratorAssertions
            .StepReasons(result, "CatalogBuild")
            .Should()
            .Contain(IncrementalStepRunReason.Modified);
        result
            .GeneratedSources.Single(s => s.HintName.EndsWith("Order.g.cs", StringComparison.Ordinal))
            .SourceText.ToString()
            .Should()
            .Contain("Order was already cancelled.");
    }

    private static (GeneratorDriver Driver, CSharpCompilation Compilation, AdditionalText EnText) _RunInitial()
    {
        var compilation = GeneratorCompilation.Create(
            "Caching.Resources",
            [(_UnrelatedPath, "public sealed class Unrelated { }")],
            ResourceGeneratorTestHarness.References.Value
        );

        var enText = new ResourceGeneratorTestHarness.InMemoryAdditionalText("/proj/Order.en.res.json", _EnJson);
        ImmutableArray<AdditionalText> texts =
        [
            enText,
            new ResourceGeneratorTestHarness.InMemoryAdditionalText("/proj/Order.ar.res.json", _ArJson),
        ];

        var driver = CSharpGeneratorDriver
            .Create(
                generators: [new ResourceCatalogGenerator().AsSourceGenerator()],
                additionalTexts: texts,
                parseOptions: GeneratorCompilation.ParseOptions,
                driverOptions: new GeneratorDriverOptions(
                    IncrementalGeneratorOutputKind.None,
                    trackIncrementalGeneratorSteps: true
                )
            )
            .RunGenerators(compilation, AbortToken);

        var initial = driver.GetRunResult().Results.Single();
        initial.Exception.Should().BeNull();
        initial.Diagnostics.Should().BeEmpty();
        initial.GeneratedSources.Should().NotBeEmpty();
        IncrementalGeneratorAssertions.AssertNoSymbolsOrSyntax(initial, _TrackedSteps);
        return (driver, compilation, enText);
    }
}
