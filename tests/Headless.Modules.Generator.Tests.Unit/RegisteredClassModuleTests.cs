// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.Loader;
using FluentValidation;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Mediator;
using Headless.Primitives;
using Headless.Reliability;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Tests;

/// <summary>
/// Runs the generated modules of two projects in a host whose container checks every registration, because what the
/// generator decides about lifetimes shows only there.
/// </summary>
public sealed class RegisteredClassModuleTests : TestBase
{
    private const string _Orders = """
        using System.Threading;
        using System.Threading.Tasks;
        using FluentValidation;
        using Headless.Features;
        using Headless.Mediator;
        using Headless.Primitives;
        using Headless.Permissions;
        using Headless.Settings;
        using Tests;

        namespace Orders;

        public sealed class Repository(CallLog log) { public CallLog Log => log; }

        public sealed class PlaceHandler(Repository repository) : IRequestHandler<PlaceCall>
        {
            public ValueTask<Result> HandleAsync(PlaceCall request, CancellationToken cancellationToken)
            {
                repository.Log.Entries.Add("handler");
                return new(Result.Success);
            }
        }

        public sealed class Rules : AbstractValidator<PlaceCall>
        {
            public Rules() { RuleFor(x => x.Log).Must(log => { log.Entries.Add("Orders.Rules"); return true; }); }
        }

        public sealed class StockRules : AbstractValidator<PlaceCall>
        {
            public StockRules(Repository repository) { RuleFor(x => x.Log).Must(log => { log.Entries.Add("Orders.StockRules"); return true; }); }
        }

        internal sealed class OrderPermissions : IPermissionDefinitionProvider { public void Define(IPermissionDefinitionContext context) { } }
        internal sealed class OrderSettings : ISettingDefinitionProvider { public void Define(ISettingDefinitionContext context) { } }
        internal sealed class OrderFeatures : IFeatureDefinitionProvider { public void Define(IFeatureDefinitionContext context) { } }
        """;

    private const string _Billing = """
        using FluentValidation;
        using Headless.Permissions;
        using Tests;

        namespace Billing;

        internal sealed class Rules : AbstractValidator<PlaceCall>
        {
            public Rules() { RuleFor(x => x.Log).Must(log => { log.Entries.Add("Billing.Rules"); return true; }); }
        }

        internal sealed class BillingPermissions : IPermissionDefinitionProvider { public void Define(IPermissionDefinitionContext context) { } }
        """;

    private const string _Jobs = """
        using Headless.Primitives;
        using System.Threading;
        using System.Threading.Tasks;
        using Headless.Jobs;
        using Tests;

        [assembly: JobScheduleMiddleware<Closing.Stamp>]
        [assembly: JobExecuteMiddleware<Closing.Audit>]

        namespace Closing;

        public sealed class Ledger(CloseLog log) { public void Write(string entry) => log.Write(entry); }

        internal sealed class Stamp(Ledger ledger) : IJobScheduleMiddleware
        {
            public ValueTask InvokeAsync(JobScheduleContext context, JobScheduleNext next, CancellationToken cancellationToken)
            {
                ledger.Write("scheduled");
                return next(cancellationToken);
            }
        }

        internal sealed class Audit(Ledger ledger) : IJobExecuteMiddleware
        {
            public async ValueTask<Result> InvokeAsync(JobExecuteContext context, JobExecuteNext next, CancellationToken cancellationToken)
            {
                ledger.Write("before");
                await next(cancellationToken);
                ledger.Write("after");

                return Result.Success;
            }
        }

        [Job("closing.day")]
        internal sealed class CloseDayJob(CloseLog log) : IJob<CloseDay>
        {
            public ValueTask<Result> HandleAsync(JobContext<CloseDay> context, CancellationToken cancellationToken)
            {
                log.Write(context.Request.Day);
                return ValueTask.FromResult(Result.Success);
            }
        }
        """;

    private static readonly MethodInfo _AddModule = typeof(SetupModules).GetMethod(
        nameof(SetupModules.AddModule),
        BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly
    )!;

    [Fact]
    public async Task should_resolve_every_role_class_that_the_modules_register()
    {
        // given
        using var projects = new Projects();
        var orders = projects.Compile("Orders", _Orders);
        var billing = projects.Compile("Billing", _Billing);
        var repository = orders.GetType("Orders.Repository", throwOnError: true)!;
        IServiceCollection services = new ServiceCollection();
        services.AddScoped<CallLog>();
        services.AddScoped(repository);

        // when
        _Add(services, orders, billing);

        // then
        await using var provider = _Build(services);
        await using var scope = provider.CreateAsyncScope();
        var registered = services
            .Where(descriptor => descriptor.ServiceType != repository)
            .Select(descriptor => (Service: descriptor.ServiceType, Class: descriptor.ImplementationType))
            .Where(entry => entry.Class?.Assembly == orders || entry.Class?.Assembly == billing)
            .ToList();
        registered
            .Select(entry => entry.Class!.FullName)
            .Distinct(StringComparer.Ordinal)
            .Should()
            .BeEquivalentTo(
                "Orders.PlaceHandler",
                "Orders.Rules",
                "Orders.StockRules",
                "Orders.OrderPermissions",
                "Orders.OrderSettings",
                "Orders.OrderFeatures",
                "Billing.Rules",
                "Billing.BillingPermissions"
            );
        registered
            .Should()
            .AllSatisfy(entry =>
                scope.ServiceProvider.GetServices(entry.Service).Should().Contain(x => x!.GetType() == entry.Class)
            );
        services.Single(x => x.ServiceType.FullName is "Orders.Rules").Lifetime.Should().Be(ServiceLifetime.Singleton);
        services
            .Single(x => x.ServiceType.FullName is "Orders.StockRules")
            .Lifetime.Should()
            .Be(ServiceLifetime.Scoped);
        provider
            .GetServices<Headless.Permissions.IPermissionDefinitionProvider>()
            .Select(definitions => definitions.GetType().Name)
            .Should()
            .Equal("OrderPermissions", "BillingPermissions");
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    [InlineData(true, 2)]
    public async Task should_run_the_validators_that_the_host_makes_in_place_of_its_own(bool isAfterModule, int count)
    {
        // given - the generator sees only its own project, so the module cannot know of these
        using var projects = new Projects();
        var orders = projects.Compile("Orders", _Orders);
        var billing = projects.Compile("Billing", _Billing);
        var rules = billing.GetType("Billing.Rules", throwOnError: true)!;
        var made = Enumerable
            .Range(0, count)
            .Select(_ => ServiceDescriptor.Singleton(typeof(IValidator<PlaceCall>), Activator.CreateInstance(rules)!));
        IServiceCollection services = new ServiceCollection();
        services.AddScoped<CallLog>();
        services.AddScoped(orders.GetType("Orders.Repository", throwOnError: true)!);

        if (!isAfterModule)
        {
            services.Add(made);
        }

        _Add(services, orders, billing);

        if (isAfterModule)
        {
            services.Add(made);
        }

        await using var provider = _Build(services);
        await using var scope = provider.CreateAsyncScope();
        var log = scope.ServiceProvider.GetRequiredService<CallLog>();

        // when
        var result = await scope.ServiceProvider.GetRequiredService<ISender>().Send(new PlaceCall(log), AbortToken);

        // then
        result.IsSuccess.Should().BeTrue();
        log.Entries.Count(entry => entry is "Billing.Rules").Should().Be(count);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task should_run_every_validator_of_a_request_once(bool isByHandBefore, bool isByHandAfter)
    {
        // given
        using var projects = new Projects();
        var orders = projects.Compile("Orders", _Orders);
        var billing = projects.Compile("Billing", _Billing);
        var hand = ServiceDescriptor.Scoped(typeof(IValidator<PlaceCall>), orders.GetType("Orders.Rules", true)!);
        IServiceCollection services = new ServiceCollection();
        services.AddScoped<CallLog>();
        services.AddScoped(orders.GetType("Orders.Repository", throwOnError: true)!);

        if (isByHandBefore)
        {
            services.Add(hand);
        }

        _Add(services, orders, billing);

        if (isByHandAfter)
        {
            services.Add(hand);
        }

        await using var provider = _Build(services);
        await using var scope = provider.CreateAsyncScope();
        var log = scope.ServiceProvider.GetRequiredService<CallLog>();

        // when
        var result = await scope.ServiceProvider.GetRequiredService<ISender>().Send(new PlaceCall(log), AbortToken);

        // then
        result.IsSuccess.Should().BeTrue();
        log.Entries[^1].Should().Be("handler");
        log.Entries[..^1].Should().BeEquivalentTo("Orders.Rules", "Orders.StockRules", "Billing.Rules");
    }

    [Fact]
    public void should_not_register_a_plain_dependency_of_a_role_class()
    {
        // given - the host registers CallLog, while Repository is a plain class that PlaceHandler and StockRules take
        using var projects = new Projects();
        var orders = projects.Compile("Orders", _Orders);
        IServiceCollection services = new ServiceCollection();
        services.AddScoped<CallLog>();
        _Add(services, orders);

        // when
        var build = () => _Build(services);

        // then - ValidateOnBuild catches the unregistered plain dependency
        build.Should().Throw<AggregateException>().WithMessage("*Orders.Repository*");
    }

    [Fact]
    public async Task should_schedule_and_run_a_job_through_the_middleware_that_the_attributes_name()
    {
        // given - the host registers the plain Ledger dependency, while the module registers the middleware classes
        using var projects = new Projects();
        var closing = projects.Compile("Closing", _Jobs);
        var ledger = closing.GetType("Closing.Ledger", throwOnError: true)!;
        var log = new CloseLog();
        using var host = _JobsHost(log, services =>
        {
            services.AddScoped(ledger);
            _Add(services, closing);
        });
        await host.StartAsync(AbortToken);

        // when
        await host.Services.GetRequiredService<IJobScheduler>().EnqueueAsync(new CloseDay("monday"), AbortToken);
        await log.Ended.WaitAsync(AbortToken);
        await host.StopAsync(AbortToken);

        // then
        log.Entries.Should().Equal("scheduled", "before", "monday", "after");
    }

    [Fact]
    public void should_not_register_the_constructor_dependencies_of_a_job_middleware()
    {
        // given - Stamp and Audit take Ledger, and the module registers only the middleware classes themselves
        using var projects = new Projects();
        var closing = projects.Compile("Closing", _Jobs);
        IServiceCollection services = new ServiceCollection();
        services.AddSingleton<CloseLog>();
        _Add(services, closing);

        // when
        var build = () => _Build(services);

        // then
        build.Should().Throw<AggregateException>().WithMessage("*Closing.Ledger*");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_use_the_job_middleware_that_the_host_registers(bool isAfterModule)
    {
        // given
        using var projects = new Projects();
        var closing = projects.Compile("Closing", _Jobs);
        var audit = closing.GetType("Closing.Audit", throwOnError: true)!;
        var ledger = closing.GetType("Closing.Ledger", throwOnError: true)!;
        var hand = ServiceDescriptor.Transient(audit, audit);
        IServiceCollection services = new ServiceCollection();
        services.AddSingleton<CloseLog>();
        services.AddScoped(ledger);

        // when
        if (!isAfterModule)
        {
            services.Add(hand);
        }

        _Add(services, closing);

        if (isAfterModule)
        {
            services.Add(hand);
        }

        // then - transient gives two objects where the line of the module gives one
        await using var provider = _Build(services);
        await using var scope = provider.CreateAsyncScope();
        scope
            .ServiceProvider.GetRequiredService(audit)
            .Should()
            .NotBeSameAs(scope.ServiceProvider.GetRequiredService(audit));
        services.Count(x => x.ServiceType == audit).Should().Be(isAfterModule ? 2 : 1);
    }

    // Development makes the host check every scope.
    private static IHost _JobsHost(CloseLog log, Action<IServiceCollection> configure)
    {
        var builder = Host.CreateApplicationBuilder(
            new HostApplicationBuilderSettings { EnvironmentName = Environments.Development, DisableDefaults = true }
        );
        builder.Services.AddSingleton(log);
        configure(builder.Services);
        builder.Services.AddHeadlessJobs(options => options.DefaultFailurePolicy<NoRetryFailurePolicy>());

        return builder.Build();
    }

    private static void _Add(IServiceCollection services, params Assembly[] projects)
    {
        foreach (var project in projects)
        {
            var module = project.GetType(project.GetName().Name + ".AppModule", throwOnError: true)!;
            _AddModule.MakeGenericMethod(module).Invoke(null, [services]);
        }
    }

    private static ServiceProvider _Build(IServiceCollection services) =>
        services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });

    /// <summary>Compiles projects with the generator and loads them.</summary>
    private sealed class Projects : IDisposable
    {
        private readonly AssemblyLoadContext _context = new(nameof(RegisteredClassModuleTests), isCollectible: true);

        public Assembly Compile(string name, string source)
        {
            GeneratorTestHelper.Run(
                GeneratorTestHelper.CreateCompilation(name, [(name + ".cs", source)]),
                out var compilation
            );
            using var stream = new MemoryStream();
            var emitted = compilation.Emit(stream);
            emitted.Success.Should().BeTrue(string.Join('\n', emitted.Diagnostics));
            stream.Position = 0;

            return _context.LoadFromStream(stream);
        }

        public void Dispose() => _context.Unload();
    }
}

/// <summary>Records what the compiled projects ran.</summary>
public sealed class CallLog
{
    public List<string> Entries { get; } = [];
}

/// <summary>Records what a compiled job and its middleware did, in order.</summary>
public sealed class CloseLog
{
    private readonly ConcurrentQueue<string> _entries = new();
    private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public IEnumerable<string> Entries => _entries;

    /// <summary>Completes when the execute middleware has seen the job return.</summary>
    public Task Ended => _ended.Task;

    public void Write(string entry)
    {
        _entries.Enqueue(entry);

        if (entry is "after")
        {
            _ended.TrySetResult();
        }
    }
}

/// <summary>The argument of the job that the compiled project runs.</summary>
public sealed record CloseDay(string Day);

/// <summary>The request that the compiled projects validate and handle.</summary>
public sealed record PlaceCall(CallLog Log) : IRequest;
