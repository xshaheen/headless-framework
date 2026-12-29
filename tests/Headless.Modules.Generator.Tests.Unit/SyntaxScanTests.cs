// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Generators;
using Headless.Modules.Generator;
using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Tests;

public sealed class SyntaxScanTests : TestBase
{
    [Fact]
    public void should_give_each_scan_its_own_values_when_two_scans_want_the_same_node()
    {
        // given one scan for every class, one for the classes named B, and one for enums
        var compilation = GeneratorTestHelper.CreateCompilation(
            "Shop",
            [("Shop.cs", "public class A; public class B; public enum C;")],
            module: ""
        );

        // when
        var result = CSharpGeneratorDriver
            .Create(new ThreeScans())
            .RunGenerators(compilation, AbortToken)
            .GetRunResult();

        // then
        result
            .GeneratedTrees.Select(tree => tree.GetText(AbortToken).ToString())
            .Should()
            .Equal("// class A, class B", "// only B", "// enum C");
    }

    private sealed class ThreeScans : IIncrementalGenerator
    {
        public void Initialize(IncrementalGeneratorInitializationContext context)
        {
            var scan = new SyntaxScan(context);

            _Write(context, "1", scan.Find((node, _) => node is ClassDeclarationSyntax, _Read("class ")));
            _Write(
                context,
                "2",
                scan.Find(
                    (node, _) => node is ClassDeclarationSyntax,
                    (found, _) => found.Node is ClassDeclarationSyntax { Identifier.ValueText: "B" } ? "only B" : null
                )
            );
            _Write(context, "3", scan.Find((node, _) => node is EnumDeclarationSyntax, _Read("enum ")));
        }

        private static Func<GeneratorSyntaxContext, CancellationToken, string?> _Read(string prefix) =>
            (found, _) => prefix + ((BaseTypeDeclarationSyntax)found.Node).Identifier.ValueText;

        private static void _Write(
            IncrementalGeneratorInitializationContext context,
            string file,
            IncrementalValuesProvider<string> values
        ) =>
            context.RegisterSourceOutput(values.CollectEquatable(), (output, found) =>
                output.AddSource(file, "// " + string.Join(", ", found))
            );
    }
}
