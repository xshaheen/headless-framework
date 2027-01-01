// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Jobs.Internal;
using Headless.Jobs.Testing.Internal;
using Headless.Primitives;
using Headless.Reliability;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Headless.Jobs.Testing;

/// <summary>
/// Configures and builds an in-process <see cref="JobWorkflowTestHarness"/> running the real in-memory Headless Jobs
/// scheduler with a controllable <see cref="FakeTimeProvider"/>.
/// </summary>
/// <remarks>
/// A job added inline with one of the <c>AddJob</c> overloads and no <c>failurePolicy</c> takes the harness's
/// <c>DefaultFailurePolicy</c> when <see cref="ConfigureJobs"/> sets one, and otherwise does not retry. A job that comes
/// from a generated module follows the host rule instead: with no policy from its attribute, <c>Tune</c>, or
/// <c>DefaultFailurePolicy</c>, <see cref="Build"/> throws, so a test never runs a job under a policy its real host does
/// not have.
/// </remarks>
public sealed class JobWorkflowTestHarnessBuilder
{
    private static readonly DateTimeOffset _DefaultStartTime = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private DateTimeOffset _startTime = _DefaultStartTime;
    private readonly List<Action<IServiceCollection>> _serviceConfigurators = [];
    private readonly List<Action<JobsOptionsBuilder>> _jobsConfigurators = [];
    private readonly List<Action<JobsCatalogBuilder, Func<FailurePolicy>?>> _inlineRegistrations = [];

    /// <summary>Sets the initial UTC time of the harness's <see cref="FakeTimeProvider"/>.</summary>
    public JobWorkflowTestHarnessBuilder StartTime(DateTimeOffset startTime)
    {
        _startTime = startTime;
        return this;
    }

    /// <summary>Configures additional application services in the harness's DI container.</summary>
    public JobWorkflowTestHarnessBuilder ConfigureServices(Action<IServiceCollection> configure)
    {
        Argument.IsNotNull(configure);
        _serviceConfigurators.Add(configure);
        return this;
    }

    /// <summary>Configures the Jobs host options (for example <c>SetMaxJobValueBytes</c>, <c>DefaultFailurePolicy</c>, or <c>AddModule</c>).</summary>
    public JobWorkflowTestHarnessBuilder ConfigureJobs(Action<JobsOptionsBuilder> configure)
    {
        Argument.IsNotNull(configure);
        _jobsConfigurators.Add(configure);
        return this;
    }

    /// <summary>Registers a generated <see cref="IJobsModule"/> in the harness host.</summary>
    public JobWorkflowTestHarnessBuilder AddModule<TModule>()
        where TModule : class, IJobsModule
    {
        _jobsConfigurators.Add(static options => options.AddModule<TModule>());
        return this;
    }

    /// <summary>Registers an inline requestless job function for testing without requiring a generated module.</summary>
    public JobWorkflowTestHarnessBuilder AddJob(
        string functionName,
        Func<JobContext, CancellationToken, ValueTask<Result>> handler,
        JobPriority priority = JobPriority.Normal,
        Func<FailurePolicy>? failurePolicy = null,
        string contractVersion = JobContract.InitialVersion
    )
    {
        JobContract.ValidateName(functionName);
        JobContract.ValidateVersion(contractVersion);
        Argument.IsNotNull(handler);

        _inlineRegistrations.Add(
            (catalog, unstatedPolicy) =>
            {
                catalog.AddFunctions(
                    new Dictionary<string, JobFunctionRegistration>(StringComparer.Ordinal)
                    {
                        [functionName] = new()
                        {
                            CronExpression = string.Empty,
                            Priority = priority,
                            Delegate = (_, ctx, ct) => handler(ctx, ct).AsTask(),
                            MaxConcurrency = 0,
                            FailurePolicy = failurePolicy ?? unstatedPolicy,
                        },
                    }
                );
                catalog.AddDescriptors(
                    new Dictionary<string, JobFunctionDescriptor>(StringComparer.Ordinal)
                    {
                        [functionName] = new(
                            functionName,
                            requestType: null,
                            string.Empty,
                            priority,
                            maxConcurrency: 0,
                            contractVersion
                        ),
                    }
                );
            }
        );

        return this;
    }

    /// <summary>
    /// Registers an inline typed-request job function for testing, deserializing <typeparamref name="TArgs"/> through
    /// the real request pipeline and wrapping <see cref="JobContext"/> in <see cref="JobContext{TArgs}"/>.
    /// </summary>
    public JobWorkflowTestHarnessBuilder AddJob<TArgs>(
        string functionName,
        Func<JobContext<TArgs>, CancellationToken, ValueTask<Result>> handler,
        JobPriority priority = JobPriority.Normal,
        Func<FailurePolicy>? failurePolicy = null,
        string contractVersion = JobContract.InitialVersion
    )
    {
        JobContract.ValidateName(functionName);
        JobContract.ValidateVersion(contractVersion);
        Argument.IsNotNull(handler);

        _inlineRegistrations.Add(
            (catalog, unstatedPolicy) =>
            {
                catalog.AddFunctions(
                    new Dictionary<string, JobFunctionRegistration>(StringComparer.Ordinal)
                    {
                        [functionName] = new()
                        {
                            CronExpression = string.Empty,
                            Priority = priority,
                            Delegate = async (sp, ctx, ct) =>
                            {
                                var request = await sp.GetRequiredService<IInternalJobManager>()
                                    .GetRequestAsync<TArgs>(ctx, ct)
                                    .ConfigureAwait(false);
                                var typedContext = new JobContext<TArgs>(ctx, request!);
                                return await handler(typedContext, ct).ConfigureAwait(false);
                            },
                            MaxConcurrency = 0,
                            FailurePolicy = failurePolicy ?? unstatedPolicy,
                        },
                    }
                );
                catalog.AddRequestTypes(
                    new Dictionary<string, (string, Type)>(StringComparer.Ordinal)
                    {
                        [functionName] = (typeof(TArgs).Name, typeof(TArgs)),
                    }
                );
                catalog.AddDescriptors(
                    new Dictionary<string, JobFunctionDescriptor>(StringComparer.Ordinal)
                    {
                        [functionName] = new(
                            functionName,
                            typeof(TArgs),
                            string.Empty,
                            priority,
                            maxConcurrency: 0,
                            contractVersion
                        ),
                    }
                );
            }
        );

        return this;
    }

    /// <summary>Registers an <see cref="IJob"/> implementation for testing, resolving it from each attempt's DI scope.</summary>
    public JobWorkflowTestHarnessBuilder AddJob<TJob>(
        string functionName,
        JobPriority priority = JobPriority.Normal,
        Func<FailurePolicy>? failurePolicy = null,
        string contractVersion = JobContract.InitialVersion
    )
        where TJob : class, IJob
    {
        JobContract.ValidateName(functionName);
        JobContract.ValidateVersion(contractVersion);

        _serviceConfigurators.Add(static services => services.AddTransient<TJob>());
        _inlineRegistrations.Add(
            (catalog, unstatedPolicy) =>
            {
                catalog.AddFunctions(
                    new Dictionary<string, JobFunctionRegistration>(StringComparer.Ordinal)
                    {
                        [functionName] = new()
                        {
                            CronExpression = string.Empty,
                            Priority = priority,
                            Delegate = (sp, ctx, ct) => sp.GetRequiredService<TJob>().ExecuteAsync(ctx, ct).AsTask(),
                            MaxConcurrency = 0,
                            JobType = typeof(TJob),
                            FailurePolicy = failurePolicy ?? unstatedPolicy,
                        },
                    }
                );
                catalog.AddDescriptors(
                    new Dictionary<string, JobFunctionDescriptor>(StringComparer.Ordinal)
                    {
                        [functionName] = new(
                            functionName,
                            requestType: null,
                            string.Empty,
                            priority,
                            maxConcurrency: 0,
                            contractVersion
                        ),
                    }
                );
            }
        );

        return this;
    }

    /// <summary>Registers an <see cref="IJob{TArgs}"/> implementation for testing, resolving it from each attempt's DI scope.</summary>
    public JobWorkflowTestHarnessBuilder AddJob<TJob, TArgs>(
        string functionName,
        JobPriority priority = JobPriority.Normal,
        Func<FailurePolicy>? failurePolicy = null,
        string contractVersion = JobContract.InitialVersion
    )
        where TJob : class, IJob<TArgs>
    {
        JobContract.ValidateName(functionName);
        JobContract.ValidateVersion(contractVersion);

        _serviceConfigurators.Add(static services => services.AddTransient<TJob>());
        _inlineRegistrations.Add(
            (catalog, unstatedPolicy) =>
            {
                catalog.AddFunctions(
                    new Dictionary<string, JobFunctionRegistration>(StringComparer.Ordinal)
                    {
                        [functionName] = new()
                        {
                            CronExpression = string.Empty,
                            Priority = priority,
                            Delegate = async (sp, ctx, ct) =>
                            {
                                var request = await sp.GetRequiredService<IInternalJobManager>()
                                    .GetRequestAsync<TArgs>(ctx, ct)
                                    .ConfigureAwait(false);
                                var typedContext = new JobContext<TArgs>(ctx, request!);
                                return await sp.GetRequiredService<TJob>()
                                    .ExecuteAsync(typedContext, ct)
                                    .ConfigureAwait(false);
                            },
                            MaxConcurrency = 0,
                            JobType = typeof(TJob),
                            FailurePolicy = failurePolicy ?? unstatedPolicy,
                        },
                    }
                );
                catalog.AddRequestTypes(
                    new Dictionary<string, (string, Type)>(StringComparer.Ordinal)
                    {
                        [functionName] = (typeof(TArgs).Name, typeof(TArgs)),
                    }
                );
                catalog.AddDescriptors(
                    new Dictionary<string, JobFunctionDescriptor>(StringComparer.Ordinal)
                    {
                        [functionName] = new(
                            functionName,
                            typeof(TArgs),
                            string.Empty,
                            priority,
                            maxConcurrency: 0,
                            contractVersion
                        ),
                    }
                );
            }
        );

        return this;
    }

    /// <summary>Builds the configured <see cref="JobWorkflowTestHarness"/>.</summary>
    public JobWorkflowTestHarness Build()
    {
        var clock = new HarnessTimeProvider(_startTime);
        var stubRegistry = new HarnessStubRegistry();
        var lifecycleHook = new HarnessLifecycleHook();
        clock.AttachTimerObserver(lifecycleHook.OnTimerCreated);
        var inlineRegistrations = _inlineRegistrations.ToArray();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton<FakeTimeProvider>(clock);
        services.AddSingleton(stubRegistry);
        services.AddSingleton(lifecycleHook);
        services.AddSingleton<IJobsExecutionLifecycleHook>(lifecycleHook);
        services.AddSingleton<HarnessExecuteMiddleware>();
        services.AddJobStateObserver();

        foreach (var configure in _serviceConfigurators)
        {
            configure(services);
        }

        Func<FailurePolicy>? unstatedPolicy = null;

        services.AddHeadlessJobs(options =>
        {
            foreach (var configure in _jobsConfigurators)
            {
                configure(options);
            }

            unstatedPolicy = options.FreezeDefaultFailurePolicy() is null
                ? static () => new NoRetryFailurePolicy()
                : null;

            // Drive scheduling deterministically through RunUntilIdleAsync rather than wall-clock background loops.
            options.DisableBackgroundServices();
            options.DisableStartupInitialization();
        });

        // Register inline jobs and the innermost harness execute middleware via one host-scoped catalog contribution.
        services.AddSingleton(new JobsModuleContribution(typeof(HarnessCatalogMarker), catalog =>
            {
                foreach (var register in inlineRegistrations)
                {
                    register(catalog, unstatedPolicy);
                }

                catalog.AddExecuteMiddleware(
                    "headless:jobs:testing:harness-execute",
                    function: null,
                    int.MaxValue,
                    static (context, next, ct) =>
                        context.Services.GetRequiredService<HarnessExecuteMiddleware>().InvokeAsync(context, next, ct)
                );
            }));

        // Register the real execution handler and cancellation registry so RunUntilIdleAsync drives the real pipeline.
        services.AddSingleton<JobsExecutionCancellationRegistry>();
        services.AddSingleton<JobsExecutionTaskHandler>();

        lifecycleHook.AttachStubRegistry(stubRegistry);
        var serviceProvider = services.BuildServiceProvider();
        return new JobWorkflowTestHarness(serviceProvider, clock, stubRegistry, lifecycleHook);
    }

    private sealed class HarnessCatalogMarker;
}
