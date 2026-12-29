// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Analyzers;
using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Tests;

/// <summary>The analyzer runs in every consumer project on every edit, so a silent creation must cost next to nothing.</summary>
public sealed class KeyDeclarationTypesTests : TestBase
{
    [Fact]
    public void should_find_nothing_when_the_compilation_references_no_key_type()
    {
        var compilation = CSharpCompilation.Create(
            "NoHeadless",
            references: [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)]
        );

        KeyDeclarationTypes.Find(compilation).Should().BeNull();
    }

    [Fact]
    public void should_allocate_nothing_for_a_type_that_is_no_key()
    {
        var compilation = AnalyzerHarness.Compile("public sealed class Sample { }", AbortToken);
        var types = KeyDeclarationTypes.Find(compilation)!;
        var dictionary = compilation.GetTypeByMetadataName("System.Collections.Generic.Dictionary`2")!;

        // The compiler builds its symbol wrappers on first use, so the first pass is not the analyzer's cost.
        _IsKey(types, dictionary).Should().BeFalse();

        var before = GC.GetAllocatedBytesForCurrentThread();
        var isKey = _IsKey(types, dictionary);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        isKey.Should().BeFalse();
        allocated.Should().Be(0);
    }

    private static bool _IsKey(KeyDeclarationTypes types, INamedTypeSymbol type)
    {
        return types.IsTopic(type) || types.IsDefinition(type) || types.IsKeyless(type) || types.IsKeyed(type);
    }
}
