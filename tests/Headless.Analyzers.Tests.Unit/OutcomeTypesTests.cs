// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Analyzers;
using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Tests;

/// <summary>The analyzer runs in every consumer project on every edit, so a silent call must cost next to nothing.</summary>
public sealed class OutcomeTypesTests : TestBase
{
    [Fact]
    public void should_find_nothing_when_the_compilation_references_no_outcome_type()
    {
        var compilation = CSharpCompilation.Create(
            "NoHeadless",
            references: [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)]
        );

        OutcomeTypes.Find(compilation).Should().BeNull();
    }

    [Fact]
    public void should_allocate_nothing_for_a_call_that_is_not_reported()
    {
        var compilation = AnalyzerHarness.Compile(
            """
            public abstract class Sample
            {
                public abstract void Nothing();
                public abstract int Number();
                public abstract Task Plain();
                public abstract Task<int> Count();
                public abstract ValueTask<List<string>> Names();
                public abstract List<Result> Results();
                public abstract Task<T> Generic<T>();
            }
            """,
            AbortToken
        );
        var types = OutcomeTypes.Find(compilation)!;
        ITypeSymbol[] returned =
        [
            .. compilation
                .GetTypeByMetadataName("Sample")!
                .GetMembers()
                .OfType<IMethodSymbol>()
                .Where(method => method.MethodKind == MethodKind.Ordinary)
                .Select(method => method.ReturnType),
        ];
        returned.Should().HaveCount(7);

        // The compiler builds its symbol wrappers on first use, so the first pass is not the analyzer's cost.
        _CountOutcomes(types, returned).Should().Be(0);

        var before = GC.GetAllocatedBytesForCurrentThread();
        var outcomes = _CountOutcomes(types, returned);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        outcomes.Should().Be(0);
        allocated.Should().Be(0);
    }

    private static int _CountOutcomes(OutcomeTypes types, ITypeSymbol[] returned)
    {
        var count = 0;

        foreach (var type in returned)
        {
            if (
                types.GetOutcome(type) is not null
                || (types.IsPlainTask(type) && type is INamedTypeSymbol { Arity: 1 })
            )
            {
                count++;
            }
        }

        return count;
    }
}
