// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.Loader;
using Headless.Jobs;
using Headless.Primitives;
using Headless.Reliability;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>Runs the generated invoker, so the constructor it picks and the scope it reads are proven, not only emitted.</summary>
public sealed class JobInvokerTests : TestBase
{
    private const string _Usings = """
        using System;
        using System.Collections.Generic;
        using System.Threading;
        using System.Threading.Tasks;
        using Headless.Jobs;
        using Headless.Primitives;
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

                public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken)
                {
                    _calls.Add(_constructor);
                    return ValueTask.FromResult(Result.Success);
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

                public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken)
                {
                    _calls.Add(_constructor);
                    return ValueTask.FromResult(Result.Success);
                }
            }
            """;

    private const string _SingleConstructorSource =
        _Usings
        + """
            [Job("ledger.close")]
            public sealed class CloseLedger(List<string> calls, Guid scopeId, int copies = 2) : IJob, IDisposable
            {
                public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken)
                {
                    calls.Add(scopeId + ":" + copies);
                    return ValueTask.FromResult(Result.Success);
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
        (await invoke(withoutClock, _Context(), AbortToken)).ThrowIfFailed();
        (await invoke(withClock, _Context(), AbortToken)).ThrowIfFailed();
        (await invoke(withoutClock, _Context(), AbortToken)).ThrowIfFailed();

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
        (await invoke(provider, _Context(), AbortToken)).ThrowIfFailed();
        (await invoke(provider, _Context(), AbortToken)).ThrowIfFailed();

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
            (await invoke(scope.ServiceProvider, _Context(), AbortToken)).ThrowIfFailed();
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

    [Fact]
    public async Task should_resolve_own_middleware_when_host_registers_it_only_by_interface()
    {
        // given — the host registers Audit under an interface before AddModule; the generated pipeline still resolves Audit
        const string source = """
            using Headless.Primitives;
            using System.Collections.Generic;
            using System.Threading;
            using System.Threading.Tasks;
            using Headless.Jobs;

            [assembly: JobExecuteMiddleware<Demo.Audit>]

            namespace Demo;

            public interface IAudit : IJobExecuteMiddleware;

            public sealed class Audit(List<string> calls) : IAudit
            {
                public ValueTask<Result> InvokeAsync(JobExecuteContext context, JobExecuteNext next, CancellationToken cancellationToken)
                {
                    calls.Add("audit");
                    return next(cancellationToken);
                }
            }

            [Job("ledger.close")]
            public sealed class CloseLedger : IJob
            {
                public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
            }
            """;

        var compilation = JobGeneratorTestHelper.CreateCompilation(
            "Jobs.SourceGenerator.Tests",
            [("Jobs.SourceGenerator.Tests.cs", source)],
            []
        );
        JobGeneratorTestHelper.Run(compilation, out var output, out _);

        using var stream = new MemoryStream();
        var emit = output.Emit(stream, cancellationToken: AbortToken);
        emit.Success.Should().BeTrue(string.Join(Environment.NewLine, emit.Diagnostics));
        stream.Position = 0;

        var assembly = new AssemblyLoadContext(name: null, isCollectible: true).LoadFromStream(stream);
        var auditInterface = assembly.GetType("Demo.IAudit", throwOnError: true)!;
        var auditType = assembly.GetType("Demo.Audit", throwOnError: true)!;
        var moduleType = assembly.GetType("Jobs.SourceGenerator.Tests.AppModule", throwOnError: true)!;

        var calls = new List<string>();
        var services = new ServiceCollection();
        services.AddSingleton(calls);
        services.AddScoped(auditInterface, auditType);

        var registerModule = moduleType.GetInterfaceMap(typeof(Headless.Hosting.IModule)).TargetMethods.Single();
        registerModule.Invoke(null, [services]);

        var registerJobs = moduleType.GetInterfaceMap(typeof(IJobsModule)).TargetMethods.Single();
        var catalog = new JobsCatalogBuilder();
        catalog.AddModule(moduleType, builder => registerJobs.Invoke(null, [builder]));

        await using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true }
        );
        await using var scope = provider.CreateAsyncScope();

        // when
        var middleware = catalog.ExecuteMiddleware.Should().ContainSingle().Which;
        var descriptor = catalog.Descriptors.Should().ContainSingle().Which.Descriptor;
        var executeContext = new JobExecuteContext(
            descriptor,
            new JobExecutionState { FunctionName = "ledger.close" },
            _Context(),
            attempt: 0,
            scope.ServiceProvider
        );
        (
            await middleware.Dispatch(executeContext, _ => ValueTask.FromResult(Result.Success), AbortToken)
        ).ThrowIfFailed();

        // then
        calls.Should().Equal("audit");

        // and — an explicit concrete registration keeps its chosen lifetime
        var singletonServices = new ServiceCollection();
        singletonServices.AddSingleton(calls);
        singletonServices.AddSingleton(auditType);
        registerModule.Invoke(null, [singletonServices]);

        await using var singletonProvider = singletonServices.BuildServiceProvider(
            new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true }
        );
        await using var firstScope = singletonProvider.CreateAsyncScope();
        await using var secondScope = singletonProvider.CreateAsyncScope();
        firstScope
            .ServiceProvider.GetRequiredService(auditType)
            .Should()
            .BeSameAs(secondScope.ServiceProvider.GetRequiredService(auditType));
    }

    private static JobContext _Context() => new() { FunctionName = "ledger.close" };

    private static JobFunctionDelegate _GeneratedInvoker(string source, out Type clockType)
    {
        var compilation = JobGeneratorTestHelper.CreateCompilation(
            "Jobs.SourceGenerator.Tests",
            [("Jobs.SourceGenerator.Tests.cs", source)],
            []
        );
        JobGeneratorTestHelper.Run(compilation, out var output, out _);

        using var stream = new MemoryStream();
        var emit = output.Emit(stream);
        emit.Success.Should().BeTrue(string.Join(Environment.NewLine, emit.Diagnostics));
        stream.Position = 0;

        // A collectible context keeps each compiled copy of the source out of the test process's default context.
        var assembly = new AssemblyLoadContext(name: null, isCollectible: true).LoadFromStream(stream);
        clockType = assembly.GetType("Demo.LedgerClock", throwOnError: true)!;

        var module = assembly.GetType("Jobs.SourceGenerator.Tests.AppModule", throwOnError: true)!;
        var register = module.GetInterfaceMap(typeof(IJobsModule)).TargetMethods.Single();
        var catalog = new JobsCatalogBuilder();
        catalog.AddModule(module, builder => register.Invoke(null, [builder]));

        return catalog
            .Build([], [], configuration: null, defaultFailurePolicy: FailurePolicyDefinition.None)
            .Functions["ledger.close"]
            .Delegate;
    }
}
