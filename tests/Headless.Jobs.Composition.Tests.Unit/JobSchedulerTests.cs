// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using System.Reflection;
using Headless.Context;
using Headless.Jobs;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class JobSchedulerTests : TestBase
{
    private static readonly JobFunctionDescriptor _TypedDescriptor = new(
        "typed",
        typeof(SampleRequest),
        "",
        JobPriority.High,
        2
    );

    private static readonly JobFunctionDescriptor _RequestlessDescriptor = new(
        "requestless",
        null,
        "",
        JobPriority.Normal,
        0
    );

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, "business-root")]
    [InlineData(true, null)]
    public async Task persisted_lineage_uses_business_parent_or_new_row_and_never_trace(
        bool hasParent,
        string? parentCorrelation
    )
    {
        await using var host = _CreateLineageHost();
        var parent = new JobContext
        {
            Id = Guid.NewGuid(),
            FunctionName = "parent",
            CorrelationId = parentCorrelation,
        };
        using var trace = new Activity("unrelated-diagnostic-trace");
        trace.Start();
        using var causalScope = hasParent ? JobCausalContext.Enter(parent) : null;

        var (id, stored) = await host.EnqueueAndLoadAsync();

        stored.ContractVersion.Should().Be("v2");
        stored.CorrelationId.Should().Be(hasParent ? parentCorrelation ?? parent.Id.ToString("D") : id.ToString("D"));
        stored.CausationId.Should().Be(hasParent ? parent.Id.ToString("D") : null);
        stored.CorrelationId.Should().NotBe(trace.TraceId.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_resolve_lineage_from_consumed_causal_scope_or_fall_back_when_correlation_is_too_long(
        bool tooLong
    )
    {
        // given: a schedule inside a consumer, where either a valid or over-limit shared causal scope is open
        await using var host = _CreateLineageHost();
        using var scope = CausalScope.Begin(tooLong ? new string('c', 250) : "order-7", "received-row");

        // when
        var (id, stored) = await host.EnqueueAndLoadAsync();

        // then
        stored.CorrelationId.Should().Be(tooLong ? id.ToString("D") : "order-7");
        stored.CausationId.Should().Be(tooLong ? null : "received-row");
    }

    [Fact]
    public async Task should_prefer_the_running_job_over_the_causal_scope()
    {
        // given
        await using var host = _CreateLineageHost();
        var parent = new JobContext
        {
            Id = Guid.NewGuid(),
            FunctionName = "parent",
            CorrelationId = "job-root",
        };
        using var scope = CausalScope.Begin("order-7", "received-row");
        using var jobScope = JobCausalContext.Enter(parent);

        // when
        var (_, stored) = await host.EnqueueAndLoadAsync();

        // then
        stored.CorrelationId.Should().Be("job-root");
        stored.CausationId.Should().Be(parent.Id.ToString("D"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_refuse_an_explicit_lineage_id_longer_than_the_limit(bool correlation)
    {
        // given
        await using var host = _CreateLineageHost();
        var tooLong = new string('c', CausalScope.IdMaxLength + 1);
        var options = correlation
            ? new JobOptions { CorrelationId = tooLong }
            : new JobOptions { CausationId = tooLong };

        // when
        var act = () => host.Scheduler.EnqueueAsync(new SampleRequest("invoice"), options, AbortToken);

        // then
        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task should_enqueue_typed_request_with_supported_options()
    {
        var harness = new SchedulerHarness();
        var request = new SampleRequest("invoice-42");

        var id = await harness.Scheduler.EnqueueAsync(
            request,
            new JobOptions
            {
                Description = "Create invoice",
                Retries = 3,
                RetryDelays = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10)],
                OnNodeDeath = NodeDeathPolicy.MarkFailed,
            },
            AbortToken
        );

        id.Should().Be(harness.PersistedId);
        var captured = harness.CapturedTimeJob;
        captured.Should().NotBeNull();
        captured.Function.Should().Be("typed");
        captured.ExecutionTime.Should().BeNull();
        captured.Description.Should().Be("Create invoice");
        captured.Retries.Should().Be(3);
        captured.RetryDelays.Should().Equal(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10));
        captured.OnNodeDeath.Should().Be(NodeDeathPolicy.MarkFailed);
        JobsHelper
            .ReadJobRequest<SampleRequest>(captured.Request!, JobsRequestSerializationOptions.Default)
            .Should()
            .Be(request);
        await harness.TimeManager.Received(1).AddAsync(Arg.Any<TimeJobEntity>(), AbortToken);
    }

    [Fact]
    public async Task should_resolve_descriptors_from_the_injected_host_registry()
    {
        var registry = JobFunctionRegistryBuilder.Build(
            [],
            [],
            [new KeyValuePair<string, JobFunctionDescriptor>(_TypedDescriptor.FunctionName, _TypedDescriptor)]
        );
        var harness = new SchedulerHarness(registry: registry);

        var id = await harness.Scheduler.EnqueueAsync(
            new SampleRequest("host-registry"),
            cancellationToken: AbortToken
        );

        id.Should().Be(harness.PersistedId);
        await harness
            .TimeManager.Received(1)
            .AddAsync(Arg.Is<TimeJobEntity>(job => job.Function == _TypedDescriptor.FunctionName), AbortToken);
    }

    [Fact]
    public async Task should_resolve_a_job_type_through_the_host_registry_that_resolved_its_cron_token()
    {
        var canonicalDescriptor = new JobFunctionDescriptor(
            "configured-requestless",
            null,
            "%Jobs:Configured:Cron%",
            JobPriority.Normal,
            0
        );
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal) { ["Jobs:Configured:Cron"] = "0 */5 * * * *" }
            )
            .Build();
        var registry = JobFunctionRegistryBuilder.Build(
            [
                new KeyValuePair<string, JobFunctionRegistration>(
                    canonicalDescriptor.FunctionName,
                    new()
                    {
                        CronExpression = canonicalDescriptor.CronExpression,
                        Priority = JobPriority.Normal,
                        MaxConcurrency = 0,
                        Delegate = static (_, _, _) => Task.CompletedTask,
                        JobType = typeof(ConfiguredJob),
                    }
                ),
            ],
            [],
            [new KeyValuePair<string, JobFunctionDescriptor>(canonicalDescriptor.FunctionName, canonicalDescriptor)],
            configuration
        );
        var harness = new SchedulerHarness(registry: registry);

        await harness.Scheduler.EnqueueAsync<ConfiguredJob>(AbortToken);

        registry.DescriptorsByJobType[typeof(ConfiguredJob)].CronExpression.Should().Be("0 */5 * * * *");
        await harness
            .TimeManager.Received(1)
            .AddAsync(Arg.Is<TimeJobEntity>(job => job.Function == canonicalDescriptor.FunctionName), AbortToken);
    }

    [Fact]
    public async Task should_schedule_requestless_delayed_job_without_payload()
    {
        var harness = new SchedulerHarness();
        var executionTime = new DateTimeOffset(2026, 7, 14, 3, 0, 0, TimeSpan.Zero);

        var id = await harness.Scheduler.ScheduleAsync<CleanupJob>(executionTime, cancellationToken: AbortToken);

        id.Should().Be(harness.PersistedId);
        var captured = harness.CapturedTimeJob;
        captured.Should().NotBeNull();
        captured.Function.Should().Be("requestless");
        captured.Request.Should().BeNull();
        captured.ExecutionTime.Should().Be(executionTime.UtcDateTime);
    }

    [Fact]
    public async Task should_schedule_typed_delayed_job_with_default_options()
    {
        var harness = new SchedulerHarness();
        var executionTime = new DateTimeOffset(2026, 7, 15, 3, 0, 0, TimeSpan.Zero);

        await harness.Scheduler.ScheduleAsync(
            new SampleRequest("delayed"),
            executionTime,
            cancellationToken: AbortToken
        );

        var captured = harness.CapturedTimeJob;
        captured.Should().NotBeNull();
        captured.ExecutionTime.Should().Be(executionTime.UtcDateTime);
        captured.Description.Should().BeNull();
        captured.Retries.Should().Be(0);
        captured.RetryDelays.Should().BeNull();
        captured.OnNodeDeath.Should().Be(NodeDeathPolicy.Retry);
    }

    [Fact]
    public async Task should_schedule_typed_recurring_definition_and_return_definition_id()
    {
        var harness = new SchedulerHarness();
        var request = new SampleRequest("daily");

        var id = await harness.Scheduler.ScheduleRecurringAsync(
            request,
            "0 0 2 * * *",
            new RecurringJobOptions
            {
                Description = "Daily invoice",
                TimeZoneId = "America/New_York",
                Retries = 2,
                RetryDelays = [TimeSpan.FromSeconds(30)],
                OnNodeDeath = NodeDeathPolicy.Retry,
            },
            AbortToken
        );

        id.Should().Be(harness.PersistedId);
        var captured = harness.CapturedCronJob;
        captured.Should().NotBeNull();
        captured.Function.Should().Be("typed");
        captured.Expression.Should().Be("0 0 2 * * *");
        captured.Description.Should().Be("Daily invoice");
        captured.TimeZoneId.Should().Be("America/New_York");
        captured.Retries.Should().Be(2);
        captured.RetryDelays.Should().Equal(TimeSpan.FromSeconds(30));
        JobsHelper
            .ReadJobRequest<SampleRequest>(captured.Request!, JobsRequestSerializationOptions.Default)
            .Should()
            .Be(request);
    }

    [Fact]
    public async Task should_schedule_requestless_recurring_definition_without_payload()
    {
        var harness = new SchedulerHarness();

        await harness.Scheduler.ScheduleRecurringAsync<CleanupJob>(
            "0 */5 * * * *",
            new RecurringJobOptions { TimeZoneId = "Etc/UTC" },
            AbortToken
        );

        var captured = harness.CapturedCronJob;
        captured.Should().NotBeNull();
        captured.Function.Should().Be("requestless");
        captured.Request.Should().BeNull();
        captured.TimeZoneId.Should().Be("Etc/UTC");
    }

    [Fact]
    public async Task should_fail_lookup_before_serialization_or_persistence()
    {
        var harness = new SchedulerHarness();

        var typed = () => harness.Scheduler.EnqueueAsync(new UnknownRequest(), cancellationToken: AbortToken);
        var unknownJob = () => harness.Scheduler.EnqueueAsync<UnregisteredJob>(AbortToken);
        var jobWithArguments = () => harness.Scheduler.EnqueueAsync<MisregisteredTypedJob>(AbortToken);

        (await typed.Should().ThrowAsync<JobFunctionNotFoundException>())
            .Which.RequestType.Should()
            .Be<UnknownRequest>();
        (await unknownJob.Should().ThrowAsync<JobFunctionNotFoundException>())
            .Which.RequestType.Should()
            .Be<UnregisteredJob>();
        await jobWithArguments.Should().ThrowAsync<ArgumentException>();
        await harness.TimeManager.DidNotReceiveWithAnyArgs().AddAsync(default!, AbortToken);
        await harness.CronManager.DidNotReceiveWithAnyArgs().AddAsync(default!, AbortToken);
    }

    [Fact]
    public async Task should_not_persist_when_request_serialization_fails()
    {
        var descriptor = new JobFunctionDescriptor(
            "unsupported",
            typeof(UnsupportedRequest),
            "",
            JobPriority.Normal,
            0
        );
        var harness = new SchedulerHarness(byRequestType: requestType =>
            requestType == typeof(UnsupportedRequest) ? descriptor : null
        );

        var act = () =>
            harness.Scheduler.EnqueueAsync(new UnsupportedRequest(typeof(string)), cancellationToken: AbortToken);

        await act.Should().ThrowAsync<NotSupportedException>();
        await harness.TimeManager.DidNotReceiveWithAnyArgs().AddAsync(default!, AbortToken);
        await harness.CronManager.DidNotReceiveWithAnyArgs().AddAsync(default!, AbortToken);
    }

    [Fact]
    public async Task should_use_configured_json_options_and_gzip_serialization()
    {
        var serializationOptions = new JobsRequestSerializationOptions
        {
            SerializerOptions = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase },
            UseGZipCompression = true,
        };
        var harness = new SchedulerHarness(serializationOptions);
        var request = new SampleRequest("compressed");

        await harness.Scheduler.EnqueueAsync(request, cancellationToken: AbortToken);

        var captured = harness.CapturedTimeJob;
        captured.Should().NotBeNull();
        JobsHelper.ReadJobRequestAsString(captured.Request!, serializationOptions).Should().Contain("\"value\"");
        JobsHelper.ReadJobRequest<SampleRequest>(captured.Request!, serializationOptions).Should().Be(request);
    }

    [Fact]
    public void gzip_request_read_enforces_expanded_size_limit()
    {
        var writeOptions = new JobsRequestSerializationOptions { UseGZipCompression = true };
        var atLimit = JobsHelper.CreateJobRequest(new byte[100], writeOptions);
        var aboveLimit = JobsHelper.CreateJobRequest(new byte[101], writeOptions);
        var readOptions = new JobsRequestSerializationOptions
        {
            UseGZipCompression = true,
            MaxDecompressedRequestBytes = 100,
        };

        JobsHelper.ReadJobRequestAsString(atLimit, readOptions).Should().HaveLength(100);

        var act = () => JobsHelper.ReadJobRequestAsString(aboveLimit, readOptions);
        act.Should().Throw<InvalidDataException>().WithMessage("*100 byte limit*");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task cancel_async_delegates_and_restarts_host_only_when_transition_is_accepted(bool accepted)
    {
        var harness = new SchedulerHarness(registry: JobFunctionRegistryBuilder.Build([], [], []));
        var jobId = Guid.NewGuid();
        harness.InternalManager.RequestTimeJobCancellationAsync(jobId, AbortToken).Returns(accepted);

        (await harness.Scheduler.CancelAsync(jobId, AbortToken)).Should().Be(accepted);

        await harness.InternalManager.Received(1).RequestTimeJobCancellationAsync(jobId, AbortToken);
        harness.HostScheduler.Received(accepted ? 1 : 0).Restart();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_restart_cron_control_only_when_transition_is_accepted(bool accepted)
    {
        var harness = new SchedulerHarness(registry: JobFunctionRegistryBuilder.Build([], [], []));
        var cronJobId = Guid.NewGuid();
        harness.InternalManager.PauseCronJobAsync(cronJobId, AbortToken).Returns(accepted);
        harness.InternalManager.ResumeCronJobAsync(cronJobId, AbortToken).Returns(accepted);

        (await harness.Scheduler.PauseCronAsync(cronJobId, AbortToken)).Should().Be(accepted);
        (await harness.Scheduler.ResumeCronAsync(cronJobId, AbortToken)).Should().Be(accepted);

        await harness.InternalManager.Received(1).PauseCronJobAsync(cronJobId, AbortToken);
        await harness.InternalManager.Received(1).ResumeCronJobAsync(cronJobId, AbortToken);
        harness.HostScheduler.Received(accepted ? 2 : 0).Restart();
    }

    [Fact]
    public void should_expose_ordinary_scheduling_and_generation_fenced_keyed_control()
    {
        var methods = typeof(IJobScheduler)
            .GetMethods(BindingFlags.Instance | BindingFlags.Public)
            .Where(static method => !Attribute.IsDefined(method, typeof(ObsoleteAttribute)))
            .ToArray();

        methods.Should().HaveCount(40);
        methods
            .Select(static method => method.Name)
            .Should()
            .Contain([
                nameof(IJobScheduler.GetWorkflowEventsAsync),
                nameof(IJobScheduler.ResumeCompensationAsync),
                nameof(IJobScheduler.SkipCompensationAsync),
                nameof(IJobScheduler.ResolveWorkflowAsync),
                nameof(IJobScheduler.RetryWorkflowAsync),
            ]);
        methods.Count(static method => method.ReturnType == typeof(Task<JobScheduleResult>)).Should().Be(9);
        methods
            .Where(static method =>
                string.Equals(method.Name, nameof(IJobScheduler.SignalAsync), StringComparison.Ordinal)
            )
            .Should()
            .HaveCount(2)
            .And.OnlyContain(static method => method.ReturnType == typeof(Task<JobSignalOutcome>));
        methods
            .Single(static method =>
                string.Equals(method.Name, nameof(IJobScheduler.CancelKeyedAsync), StringComparison.Ordinal)
            )
            .GetParameters()
            .Select(static parameter => parameter.ParameterType)
            .Should()
            .Equal(typeof(JobKeyScope), typeof(JobKey), typeof(long), typeof(CancellationToken));
        var keyedSchedules = methods.Where(static method =>
            method.Name is nameof(IJobScheduler.ScheduleKeyedAsync) or nameof(IJobScheduler.ReplaceKeyedAsync)
        );
        keyedSchedules.Should().HaveCount(8);
        keyedSchedules
            .Should()
            .OnlyContain(method =>
                method.GetParameters().Any(static parameter => parameter.ParameterType == typeof(DateTimeOffset))
            );
        methods.Count(static method => method.ReturnType == typeof(Task<Guid>)).Should().Be(17);

        void AssertSingleArgMethod<TReturn>(string name, Type argType, bool nonGenericOnly = false)
        {
            var method = methods.Single(candidate =>
                string.Equals(candidate.Name, name, StringComparison.Ordinal)
                && (
                    !nonGenericOnly
                    || (!candidate.IsGenericMethodDefinition && candidate.GetParameters()[0].ParameterType == argType)
                )
            );
            method.ReturnType.Should().Be<TReturn>();
            method
                .GetParameters()
                .Select(static parameter => parameter.ParameterType)
                .Should()
                .Equal(argType, typeof(CancellationToken));
            method.GetParameters()[^1].HasDefaultValue.Should().BeTrue();
        }

        AssertSingleArgMethod<Task<bool>>(nameof(IJobScheduler.CancelAsync), typeof(Guid));
        AssertSingleArgMethod<Task<bool>>(nameof(IJobScheduler.CancelWorkflowAsync), typeof(Guid));
        AssertSingleArgMethod<Task<JobWorkflowRun?>>(nameof(IJobScheduler.GetWorkflowAsync), typeof(Guid));
        AssertSingleArgMethod<Task<bool>>(nameof(IJobScheduler.PauseCronAsync), typeof(Guid));
        AssertSingleArgMethod<Task<bool>>(nameof(IJobScheduler.ResumeCronAsync), typeof(Guid));
        AssertSingleArgMethod<Task<JobRequeueOutcome>>(nameof(IJobScheduler.RequeueAsync), typeof(Guid));
        AssertSingleArgMethod<Task<JobRequeueOutcome>>(nameof(IJobScheduler.RequeueOccurrenceAsync), typeof(Guid));
        AssertSingleArgMethod<Task<Guid>>(
            nameof(IJobScheduler.EnqueueAsync),
            typeof(JobWorkflow),
            nonGenericOnly: true
        );

        bool[] modes = [true, false];
        foreach (var argumentTyped in modes)
        {
            _AssertOverload(methods, nameof(IJobScheduler.EnqueueAsync), argumentTyped, typeof(JobOptions));
            _AssertOverload(
                methods,
                nameof(IJobScheduler.ScheduleAsync),
                argumentTyped,
                typeof(DateTimeOffset),
                typeof(JobOptions)
            );
            _AssertOverload(
                methods,
                nameof(IJobScheduler.ScheduleRecurringAsync),
                argumentTyped,
                typeof(string),
                typeof(RecurringJobOptions)
            );
        }

        typeof(JobOptions)
            .GetProperties(BindingFlags.Instance | BindingFlags.Public)
            .Select(static property => property.Name)
            .Should()
            .BeEquivalentTo(
                nameof(JobOptions.CorrelationId),
                nameof(JobOptions.CausationId),
                nameof(JobOptions.Description),
                nameof(JobOptions.Retries),
                nameof(JobOptions.RetryDelays),
                nameof(JobOptions.OnNodeDeath),
                nameof(JobOptions.TenantId),
                nameof(JobOptions.Culture),
                nameof(JobOptions.UICulture),
                nameof(JobOptions.IsSystemJob),
                nameof(JobOptions.IdempotencyKey),
                nameof(JobOptions.IdempotencyTtl)
            );
        typeof(RecurringJobOptions)
            .GetProperties(BindingFlags.Instance | BindingFlags.Public)
            .Select(static property => property.Name)
            .Should()
            .BeEquivalentTo(
                nameof(RecurringJobOptions.CorrelationId),
                nameof(RecurringJobOptions.CausationId),
                nameof(RecurringJobOptions.TimeZoneId),
                nameof(RecurringJobOptions.Culture),
                nameof(RecurringJobOptions.UICulture),
                nameof(RecurringJobOptions.Description),
                nameof(RecurringJobOptions.Retries),
                nameof(RecurringJobOptions.RetryDelays),
                nameof(RecurringJobOptions.OnNodeDeath)
            );
    }

    [Fact]
    public void should_register_the_facade_for_the_configured_entity_pair()
    {
        // IJobScheduler (and the ITimeJobManager<>/ICronJobManager<> facades) are scoped — resolve them from a
        // scope, on a ValidateScopes host, so a captive-dependency regression fails loud here.
        static void AssertScopedScheduler<TExpected>(Action<IServiceCollection> register)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            register(services);
            using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
            using var scope = provider.CreateScope();
            scope.ServiceProvider.GetRequiredService<IJobScheduler>().Should().BeOfType<TExpected>();
        }

        AssertScopedScheduler<JobScheduler<TimeJobEntity, CronJobEntity>>(static services =>
            services.AddHeadlessJobs(static options => options.DisableBackgroundServices())
        );
        AssertScopedScheduler<JobScheduler<CustomTimeJob, CustomCronJob>>(static services =>
            services.AddHeadlessJobs<CustomTimeJob, CustomCronJob>(static options =>
                options.DisableBackgroundServices()
            )
        );
    }

    private static LineageHost _CreateLineageHost()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessJobs(static options => options.DisableBackgroundServices());
        var descriptor = new JobFunctionDescriptor("lineage", typeof(SampleRequest), "", JobPriority.Normal, 0, "v2");
        services.AddSingleton(
            JobFunctionRegistryBuilder.Build(
                [
                    new KeyValuePair<string, JobFunctionRegistration>(
                        "lineage",
                        new()
                        {
                            CronExpression = "",
                            Priority = JobPriority.Normal,
                            MaxConcurrency = 0,
                            Delegate = static (_, _, _) => Task.CompletedTask,
                        }
                    ),
                ],
                [
                    new KeyValuePair<string, (string, Type)>(
                        "lineage",
                        (typeof(SampleRequest).FullName!, typeof(SampleRequest))
                    ),
                ],
                [new KeyValuePair<string, JobFunctionDescriptor>("lineage", descriptor)]
            )
        );
        var provider = services.BuildServiceProvider();

        return new LineageHost(provider);
    }

    private sealed class LineageHost(ServiceProvider provider) : IAsyncDisposable
    {
        public IJobScheduler Scheduler => provider.GetRequiredService<IJobScheduler>();

        public async Task<(Guid Id, TimeJobEntity Stored)> EnqueueAndLoadAsync()
        {
            var id = await Scheduler.EnqueueAsync(new SampleRequest("invoice"), cancellationToken: AbortToken);
            var persistence = provider.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
            var stored = await persistence.GetTimeJobByIdAsync(id, AbortToken);
            stored.Should().NotBeNull();

            return (id, stored);
        }

        public ValueTask DisposeAsync() => provider.DisposeAsync();
    }

    private sealed class SchedulerHarness
    {
        public ITimeJobManager<TimeJobEntity> TimeManager { get; } = Substitute.For<ITimeJobManager<TimeJobEntity>>();
        public ICronJobManager<CronJobEntity> CronManager { get; } = Substitute.For<ICronJobManager<CronJobEntity>>();
        public IInternalJobManager InternalManager { get; } = Substitute.For<IInternalJobManager>();
        public IJobsHostScheduler HostScheduler { get; } = Substitute.For<IJobsHostScheduler>();
        public Guid PersistedId { get; } = Guid.NewGuid();
        public TimeJobEntity? CapturedTimeJob { get; private set; }
        public CronJobEntity? CapturedCronJob { get; private set; }
        public IJobScheduler Scheduler { get; }

        public SchedulerHarness(
            JobsRequestSerializationOptions? serializationOptions = null,
            Func<Type, JobFunctionDescriptor?>? byRequestType = null,
            JobFunctionRegistry? registry = null
        )
        {
            TimeManager
                .AddAsync(default!, AbortToken)
                .ReturnsForAnyArgs(call =>
                {
                    CapturedTimeJob = call.Arg<TimeJobEntity>();
                    CapturedTimeJob.Id = PersistedId;
                    return Task.FromResult(CapturedTimeJob);
                });
            CronManager
                .AddAsync(default!, AbortToken)
                .ReturnsForAnyArgs(call =>
                {
                    CapturedCronJob = call.Arg<CronJobEntity>();
                    CapturedCronJob.Id = PersistedId;
                    return Task.FromResult(CapturedCronJob);
                });

            Scheduler = registry is not null
                ? new JobScheduler<TimeJobEntity, CronJobEntity>(
                    TimeManager,
                    CronManager,
                    registry,
                    InternalManager,
                    HostScheduler,
                    serializationOptions ?? JobsRequestSerializationOptions.Default,
                    JobSchedulingPolicies.Empty
                )
                : new JobScheduler<TimeJobEntity, CronJobEntity>(
                    TimeManager,
                    CronManager,
                    byRequestType
                        ?? (static requestType => requestType == typeof(SampleRequest) ? _TypedDescriptor : null),
                    static functionName =>
                        string.Equals(functionName, _RequestlessDescriptor.FunctionName, StringComparison.Ordinal)
                            ? _RequestlessDescriptor
                            : null,
                    InternalManager,
                    HostScheduler,
                    descriptorByJobType: static jobType =>
                        jobType == typeof(CleanupJob) ? _RequestlessDescriptor
                        : jobType == typeof(MisregisteredTypedJob) ? _TypedDescriptor
                        : null,
                    serializationOptions: serializationOptions
                );
        }
    }

    /// <summary>
    /// Asserts the options overload of one scheduling verb: the argument-typed form takes the argument first, and the
    /// job-typed form names the job only as its type argument, constrained to <see cref="IJob"/>.
    /// </summary>
    private static void _AssertOverload(
        MethodInfo[] methods,
        string name,
        bool argumentTyped,
        params Type[] trailingParameterTypes
    )
    {
        var leading = argumentTyped ? 1 : 0;
        var method = methods.Single(candidate =>
            string.Equals(candidate.Name, name, StringComparison.Ordinal)
            && candidate.IsGenericMethodDefinition
            && candidate.GetParameters().Length == trailingParameterTypes.Length + leading + 1
            && candidate.GetParameters()[0].ParameterType.IsGenericParameter == argumentTyped
        );
        var parameters = method.GetParameters();
        var typeArgument = method.GetGenericArguments().Should().ContainSingle().Subject;

        if (argumentTyped)
        {
            typeArgument.GetGenericParameterConstraints().Should().BeEmpty();
        }
        else
        {
            typeArgument.GetGenericParameterConstraints().Should().Equal(typeof(IJob));
        }

        parameters[leading..^1].Select(parameter => parameter.ParameterType).Should().Equal(trailingParameterTypes);
        parameters[^2].HasDefaultValue.Should().BeFalse();
        parameters[^1].ParameterType.Should().Be<CancellationToken>();
        parameters[^1].HasDefaultValue.Should().BeTrue();
    }

    private sealed record SampleRequest(string Value);

    private sealed record UnknownRequest;

    private sealed record UnsupportedRequest(Type Value);

    private abstract class NoopJob : IJob
    {
        public ValueTask ExecuteAsync(JobContext context, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;
    }

    private sealed class CleanupJob : NoopJob;

    private sealed class ConfiguredJob : NoopJob;

    private sealed class UnregisteredJob : NoopJob;

    /// <summary>A hand-written registration that maps a job class to a typed descriptor, which scheduling rejects.</summary>
    private sealed class MisregisteredTypedJob : NoopJob;

    private sealed class CustomTimeJob : TimeJobEntity<CustomTimeJob>;

    private sealed class CustomCronJob : CronJobEntity;
}
