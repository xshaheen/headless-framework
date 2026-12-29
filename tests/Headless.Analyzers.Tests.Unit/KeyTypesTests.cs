// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Analyzers;
using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Tests;

/// <summary>The analyzer runs in every consumer project on every edit, so a silent call must cost next to nothing.</summary>
public sealed class KeyTypesTests : TestBase
{
    [Fact]
    public void should_find_nothing_when_the_compilation_references_no_cache_or_lock()
    {
        var compilation = CSharpCompilation.Create(
            "NoHeadless",
            references: [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)]
        );

        KeyTypes.Find(compilation).Should().BeNull();
        KeyDeclarationTypes.Find(compilation).Should().BeNull();
    }

    [Fact]
    public void should_allocate_nothing_for_a_call_that_is_not_reported()
    {
        var compilation = AnalyzerHarness.Compile("public sealed class Sample { }", AbortToken);
        var types = KeyTypes.Find(compilation)!;
        var declarations = KeyDeclarationTypes.Find(compilation)!;
        var dictionary = compilation.GetTypeByMetadataName("System.Collections.Generic.Dictionary`2")!;
        var tryAdd = dictionary.GetMembers("TryAdd").OfType<IMethodSymbol>().Single();
        var (key, value) = (tryAdd.Parameters[0], tryAdd.Parameters[1]);

        // The compiler builds its symbol wrappers on first use, so the first pass is not the analyzer's cost.
        _TakesKeys(types, declarations, dictionary, key, value).Should().BeFalse();

        var before = GC.GetAllocatedBytesForCurrentThread();
        var takesKeys = _TakesKeys(types, declarations, dictionary, key, value);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        takesKeys.Should().BeFalse();
        allocated.Should().Be(0);
    }

    private static bool _TakesKeys(
        KeyTypes types,
        KeyDeclarationTypes declarations,
        INamedTypeSymbol type,
        IParameterSymbol key,
        IParameterSymbol value
    )
    {
        return KeyTypes.GetFamily(value) is not null
            || (KeyTypes.GetFamily(key) is { } family && types.TakesKeys(type, family))
            || declarations.IsDefinition(type)
            || declarations.IsKeyless(type)
            || declarations.IsKeyed(type);
    }
}
