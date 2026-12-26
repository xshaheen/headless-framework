// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.Loader;
using Headless.Jobs;
using Headless.Jobs.SourceGenerator;
using Headless.Reliability;
using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>Runs the generated invoker, so the constructor it picks and the scope it reads are proven, not only emitted.</summary>
public sealed class GeneratedInvokerTests : TestBase
{
    private const string _Usings = """
        using System;
        using System.Collections.Generic;
        using System.Threading;
        using System.Threading.Tasks;
        using Headless.Jobs;
        using Microsoft.Extensions.DependencyInjection;

        namespace Demo;

        public sealed class LedgerClock;

        """;

    // Two public constructors and no preferred one: which runs depends on what the run's scope can resolve.
    private const string _OverloadedConstructorSource =
        _Usings
        + """
            [Job("ledger.close")]
            public sealed class CloseLedger : IJob
            {
                private readonly List<string> _calls;
                private readonly string _constructor;

                public CloseLedger(List<string> calls) => (_calls, _constructor) = (calls, "short");

                public CloseLedger(List<string> calls, LedgerClock clock) => (_calls, _constructor) = (calls, "long");

                public ValueTask ExecuteAsync(JobContext context, CancellationToken cancellationToken)
                {
                    _calls.Add(_constructor);
                    return ValueTask.CompletedTask;
                }
            }
            """;

    // Two public constructors, one preferred: the preferred one runs even where the longer one could resolve.
    private const string _PreferredConstructorSource =
        _Usings
        + """
            [Job("ledger.close")]
            public sealed class CloseLedger : IJob
            {
                private readonly List<string> _calls;
                private readonly string _constructor;

                [ActivatorUtilitiesConstructor]
                public CloseLedger(List<string> calls) => (_calls, _constructor) = (calls, "preferred");

                public CloseLedger(List<string> calls, LedgerClock clock) => (_calls, _constructor) = (calls, "long");

                public ValueTask ExecuteAsync(JobContext context, CancellationToken cancellationToken)
                {
                    _calls.Add(_constructor);
                    return ValueTask.CompletedTask;
                }
            }
            """;

    private const string _SingleConstructorSource =
        _Usings
        + """
            [Job("ledger.close")]
            public sealed class CloseLedger(List<string> calls, Guid scopeId, int copies = 2) : IJob, IDisposable
            {
                public ValueTask ExecuteAsync(JobContext context, CancellationToken cancellationToken)
                {
                    calls.Add(scopeId + ":" + copies);
                    return ValueTask.CompletedTask;
                }

                public void Dispose() => calls.Add("disposed");
            }
            """;

    [Fact]
    public async Task should_pick_the_constructor_each_scope_can_resolve_when_a_job_has_several()
    {
        // given
        var invoke = _GeneratedInvoker(_OverloadedConstructorSource, out var clockType);
        var calls = new List<string>();
        await using var withoutClock = new ServiceCollection().AddSingleton(calls).BuildServiceProvider();
        await using var withClock = new ServiceCollection()
            .AddSingleton(calls)
            .AddSingleton(clockType)
            .BuildServiceProvider();

        // when
        await invoke(withoutClock, _Context(), AbortToken);
        await invoke(withClock, _Context(), AbortToken);
        await invoke(withoutClock, _Context(), AbortToken);

        // then: the longest resolvable constructor, chosen on every run
        calls.Should().Equal("short", "long", "short");
    }

    [Fact]
    public async Task should_build_a_job_through_its_preferred_constructor_when_it_marks_one()
    {
        // given
        var invoke = _GeneratedInvoker(_PreferredConstructorSource, out var clockType);
        var calls = new List<string>();
        await using var provider = new ServiceCollection()
            .AddSingleton(calls)
            .AddSingleton(clockType)
            .BuildServiceProvider();

        // when
        await invoke(provider, _Context(), AbortToken);
        await invoke(provider, _Context(), AbortToken);

        // then
        calls.Should().Equal("preferred", "preferred");
    }

    [Fact]
    public async Task should_build_and_release_a_fresh_job_from_each_runs_own_scope()
    {
        // given
        var invoke = _GeneratedInvoker(_SingleConstructorSource, out _);
        var calls = new List<string>();
        var ids = new Queue<Guid>([Guid.NewGuid(), Guid.NewGuid()]);
        var expected = ids.ToArray();
        await using var provider = new ServiceCollection()
            .AddSingleton(calls)
            .AddScoped(typeof(Guid), _ => ids.Dequeue())
            .BuildServiceProvider();

        // when
        for (var run = 0; run < 2; run++)
        {
            await using var scope = provider.CreateAsyncScope();
            await invoke(scope.ServiceProvider, _Context(), AbortToken);
        }

        // then
        calls.Should().Equal($"{expected[0]}:2", "disposed", $"{expected[1]}:2", "disposed");
    }

    [Fact]
    public async Task should_fail_with_the_missing_service_when_the_scope_cannot_build_the_job()
    {
        // given
        var invoke = _GeneratedInvoker(_SingleConstructorSource, out _);
        await using var provider = new ServiceCollection().BuildServiceProvider();

        // when
        var act = () => invoke(provider, _Context(), AbortToken);

        // then
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Unable to resolve service*");
    }

    private static JobContext _Context() => new() { FunctionName = "ledger.close" };

    private static JobFunctionDelegate _GeneratedInvoker(string source, out Type clockType)
    {
        var compilation = GeneratorTestHelper.CreateCompilation(
            "Jobs.SourceGenerator.Tests",
            [("Jobs.SourceGenerator.Tests.cs", source)],
            []
        );
        CSharpGeneratorDriver
            .Create(
                [new JobsIncrementalSourceGenerator().AsSourceGenerator()],
                parseOptions: GeneratorCompilation.ParseOptions
            )
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);

        using var stream = new MemoryStream();
        var emit = output.Emit(stream);
        emit.Success.Should().BeTrue(string.Join(Environment.NewLine, emit.Diagnostics));
        stream.Position = 0;

        // A collectible context keeps each compiled copy of the source out of the test process's default context.
        var assembly = new AssemblyLoadContext(name: null, isCollectible: true).LoadFromStream(stream);
        clockType = assembly.GetType("Demo.LedgerClock", throwOnError: true)!;

        var module = assembly.GetType("Jobs.SourceGenerator.Tests.JobsModule", throwOnError: true)!;
        var register = module.GetInterfaceMap(typeof(IJobsModule)).TargetMethods.Single();
        var catalog = new JobsCatalogBuilder();
        catalog.AddModule(module, builder => register.Invoke(null, [builder]));

        return catalog
            .Build([], [], configuration: null, defaultFailurePolicy: FailurePolicyDefinition.None)
            .Functions["ledger.close"]
            .Delegate;
    }
}
