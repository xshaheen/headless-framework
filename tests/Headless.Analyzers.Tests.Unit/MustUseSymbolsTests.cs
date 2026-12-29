// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Analyzers;
using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Tests;

/// <summary>The analyzer runs in every consumer project on every edit, so a silent call must cost next to nothing.</summary>
public sealed class MustUseSymbolsTests : TestBase
{
    [Fact]
    public void should_find_nothing_when_the_compilation_does_not_reference_must_use_attribute()
    {
        var compilation = CSharpCompilation.Create(
            "NoHeadless",
            references: [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)]
        );

        MustUseSymbols.Find(compilation).Should().BeNull();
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

            public sealed class DerivedSample : Sample, IDisposable
            {
                public override void Nothing() { }
                public override int Number() => 0;
                public override Task Plain() => Task.CompletedTask;
                public override Task<int> Count() => Task.FromResult(0);
                public override ValueTask<List<string>> Names() => ValueTask.FromResult(new List<string>());
                public override List<Result> Results() => [];
                public override Task<T> Generic<T>() => Task.FromResult(default(T)!);
                public void Dispose() { }
            }
            """,
            AbortToken
        );
        var symbols = MustUseSymbols.Find(compilation)!;
        var derived = compilation.GetTypeByMetadataName("DerivedSample")!;
        IMethodSymbol[] methods =
        [
            .. compilation
                .GetTypeByMetadataName("Sample")!
                .GetMembers()
                .OfType<IMethodSymbol>()
                .Where(method => method.MethodKind == MethodKind.Ordinary),
        ];
        methods.Should().HaveCount(7);

        // The compiler builds its symbol wrappers and our symbol cache fills on first use, so the first pass is not
        // the steady-state cost on subsequent edits and calls.
        _CountRequired(symbols, methods, derived).Should().Be(0);

        var before = GC.GetAllocatedBytesForCurrentThread();
        var required = _CountRequired(symbols, methods, derived);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        required.Should().Be(0);
        allocated.Should().Be(0);
    }

    private static int _CountRequired(MustUseSymbols symbols, IMethodSymbol[] methods, ITypeSymbol receiverType)
    {
        var count = 0;

        foreach (var method in methods)
        {
            if (
                symbols.GetMethodMark(method, receiverType).IsRequired
                || symbols.TryGetTypeMustUse(method.ReturnType, out _, out _)
                || (symbols.IsPlainTask(method.ReturnType) && method.ReturnType is INamedTypeSymbol { Arity: 1 })
            )
            {
                count++;
            }
        }

        return count;
    }
}
