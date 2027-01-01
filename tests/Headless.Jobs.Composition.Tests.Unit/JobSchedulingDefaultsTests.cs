// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.Jobs.Internal;
using Headless.Jobs.Managers;
using Headless.Primitives;
using Headless.Reliability;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

public sealed class JobSchedulingDefaultsTests : TestBase
{
    private static readonly JobFunctionDescriptor _Typed = new(
        "typed-defaults",
        typeof(Request),
        "",
        JobPriority.Normal,
        0
    );

    private static readonly JobFunctionDescriptor _Requestless = new(
        "requestless-defaults",
        null,
        "",
        JobPriority.Normal,
        0
    );

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task relative_schedules_carry_the_delay_to_the_store_and_absolute_schedules_keep_the_instant(
        bool fluent
    )
    {
        // A relative schedule reaches the manager with no due time and its delay alongside: the store, not this node,
        // turns the delay into an instant.
        var h = _CreateScheduler();
        var twoHours = TimeSpan.FromHours(2);
        await (
            fluent
                ? h.Scheduler.ScheduleAfterAsync(new Request(), twoHours, o => o.WithRetries(0), AbortToken)
                : h.Scheduler.ScheduleAfterAsync(new Request(), twoHours, AbortToken)
        );
        await h
            .Time.Received(1)
            .AddAsync(
                Arg.Is<TimeJobEntity>(j =>
                    string.Equals(j.Function, _Typed.FunctionName, StringComparison.Ordinal) && j.ScheduledAt == null
                ),
                twoHours,
                AbortToken
            );

        await (
            fluent
                ? h.Scheduler.ScheduleAfterAsync<RequestlessJob>(TimeSpan.Zero, o => o.WithRetries(0), AbortToken)
                : h.Scheduler.ScheduleAfterAsync<RequestlessJob>(TimeSpan.Zero, AbortToken)
        );
        await h
            .Time.Received(1)
            .AddAsync(
                Arg.Is<TimeJobEntity>(j =>
                    string.Equals(j.Function, _Requestless.FunctionName, StringComparison.Ordinal)
                    && j.ScheduledAt == null
                ),
                TimeSpan.Zero,
                AbortToken
            );

        var offset = new DateTimeOffset(2026, 9, 5, 18, 0, 0, TimeSpan.FromHours(3));
        await (
            fluent
                ? h.Scheduler.ScheduleAsync(new Request(), offset, o => o.WithRetries(0), AbortToken)
                : h.Scheduler.ScheduleAsync(new Request(), offset, AbortToken)
        );
        await h.Time.Received(1).AddAsync(Arg.Is<TimeJobEntity>(j => j.ScheduledAt == offset), AbortToken);
        await h.Time.Received(1).AddAsync(Arg.Any<TimeJobEntity>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task idempotent_relative_schedule_carries_the_delay_with_the_idempotency_window()
    {
        var h = _CreateScheduler();

        await h.Scheduler.ScheduleAfterAsync<RequestlessJob>(
            TimeSpan.FromMinutes(10),
            o => o.WithIdempotencyKey("delayed-key").WithIdempotencyTtl(TimeSpan.FromHours(1)),
            AbortToken
        );

        await h
            .Time.Received(1)
            .AddIdempotentAsync(
                Arg.Is<TimeJobEntity>(j => j.ScheduledAt == null),
                "delayed-key",
                TimeSpan.FromHours(1),
                TimeSpan.FromMinutes(10),
                AbortToken
            );
        await h.Time.DidNotReceiveWithAnyArgs().AddIdempotentAsync(default!, default!, default, AbortToken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void a_negative_delay_throws_synchronously_before_the_manager_is_called(bool fluent)
    {
        var h = _CreateScheduler();
        var neg = TimeSpan.FromTicks(-1);
        Action typed = () =>
            _ = fluent
                ? h.Scheduler.ScheduleAfterAsync(new Request(), neg, _ => { }, AbortToken)
                : h.Scheduler.ScheduleAfterAsync(new Request(), neg, AbortToken);
        Action requestless = () =>
            _ = fluent
                ? h.Scheduler.ScheduleAfterAsync<RequestlessJob>(neg, _ => { }, AbortToken)
                : h.Scheduler.ScheduleAfterAsync<RequestlessJob>(neg, AbortToken);

        typed.Should().Throw<ArgumentOutOfRangeException>();
        requestless.Should().Throw<ArgumentOutOfRangeException>();
        h.Time.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task a_delayed_job_on_the_in_memory_store_is_due_at_the_store_clock_plus_the_delay()
    {
        var storeNow = new DateTimeOffset(2026, 9, 5, 12, 0, 0, TimeSpan.Zero);
        await using var host = _CreateHost(_ => { }, new FakeTimeProvider(storeNow));

        var id = await host.Scheduler.ScheduleAfterAsync<RequestlessJob>(TimeSpan.FromMinutes(10), AbortToken);

        (await host.GetTimeJobAsync(id)).ScheduledAt.Should().Be(storeNow.AddMinutes(10));
    }

    [Fact]
    public async Task a_schedule_middleware_that_sets_an_absolute_time_wins_over_the_delay()
    {
        await using var host = _CreateHost(
            o => o.AddModule<AbsoluteTimeMiddlewareModule>(),
            new FakeTimeProvider(new DateTimeOffset(2026, 9, 5, 12, 0, 0, TimeSpan.Zero))
        );

        var id = await host.Scheduler.ScheduleAfterAsync(new Request(), TimeSpan.FromMinutes(10), AbortToken);

        (await host.GetTimeJobAsync(id)).ScheduledAt.Should().Be(AbsoluteTimeMiddlewareModule.ScheduledAt);
    }

    [Fact]
    public async Task a_delay_that_overflows_the_store_instant_throws_and_writes_no_row()
    {
        await using var host = _CreateHost(_ => { }, new FakeTimeProvider(DateTimeOffset.MaxValue.AddSeconds(-1)));

        var overflow = () => host.Scheduler.ScheduleAfterAsync<RequestlessJob>(TimeSpan.FromSeconds(2), AbortToken);

        await overflow.Should().ThrowAsync<ArgumentOutOfRangeException>();
        (await host.Store.GetTimeJobsAsync(predicate: null, AbortToken)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task failure_policy_defaults_apply_to_ordinary_keyed_and_chain_nodes(bool fluent)
    {
        // One immediate retry, then one delayed retry of 2 seconds: stored as 2 retries waiting 0 and 2 seconds.
        var policies = new JobSchedulingPolicies(
            new JobOptions(),
            new() { [typeof(Request)] = new JobOptions { OnNodeDeath = NodeDeathPolicy.MarkFailed } },
            [],
            _Registry(defaultPolicy: p => p.Immediate(1).Delayed(1, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5)))
        );
        var h = _CreateScheduler(policies);
        await (
            fluent
                ? h.Scheduler.EnqueueAsync(
                    new Request(),
                    o => o.WithRetryDelays(TimeSpan.FromSeconds(7)).WithDescription("invocation"),
                    AbortToken
                )
                : h.Scheduler.EnqueueAsync(
                    new Request(),
                    new JobOptions { RetryDelays = [TimeSpan.FromSeconds(7)], Description = "invocation" },
                    AbortToken
                )
        );
        var ordinary = h.LastTimeJob;
        ordinary.Should().NotBeNull();
        ordinary.Retries.Should().Be(2);
        ordinary.RetryDelays.Should().Equal(TimeSpan.FromSeconds(7));
        ordinary.OnNodeDeath.Should().Be(NodeDeathPolicy.MarkFailed);
        ordinary.Description.Should().Be("invocation");

        await h.Scheduler.ScheduleKeyedAsync(
            new JobKey("invoice"),
            new Request(),
            DateTimeOffset.UnixEpoch,
            AbortToken
        );
        await h
            .Time.Received(1)
            .ScheduleKeyedAsync(
                Arg.Any<JobKey>(),
                Arg.Is<TimeJobEntity>(j =>
                    j.Retries == 2 && j.RetryDelays!.SequenceEqual(new[] { TimeSpan.Zero, TimeSpan.FromSeconds(2) })
                ),
                null,
                AbortToken
            );

        var chain = JobWorkflow.Start(new Request());
        chain.Root.Then<RequestlessJob>();
        await h.Scheduler.EnqueueAsync(chain.Build(), AbortToken);
        var root = h.LastTimeJob!;
        root.Retries.Should().Be(2);
        root.RetryDelays.Should().Equal(TimeSpan.Zero, TimeSpan.FromSeconds(2));
        root.RetryDelays![0] = TimeSpan.FromSeconds(123);
        var child = root.Children.Should().ContainSingle().Subject;
        child.Retries.Should().Be(2);
        child.RetryDelays.Should().Equal(TimeSpan.Zero, TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task call_retries_replace_the_flattened_policy_and_keep_only_the_call_delays()
    {
        var policies = new JobSchedulingPolicies(
            new JobOptions(),
            [],
            [],
            _Registry(defaultPolicy: p => p.Immediate(3))
        );
        var h = _CreateScheduler(policies);

        await h.Scheduler.EnqueueAsync(new Request(), o => o.WithRetries(0), AbortToken);
        h.LastTimeJob!.Retries.Should().Be(0);
        h.LastTimeJob.RetryDelays.Should().BeNull();

        await h.Scheduler.EnqueueAsync(
            new Request(),
            o => o.WithRetries(1).WithRetryDelays(TimeSpan.FromSeconds(4)),
            AbortToken
        );
        h.LastTimeJob.Retries.Should().Be(1);
        h.LastTimeJob.RetryDelays.Should().Equal(TimeSpan.FromSeconds(4));
    }

    [Fact]
    public async Task invalid_fluent_retry_and_node_death_settings_fail_before_persistence()
    {
        var h = _CreateScheduler();
        Func<Task<Guid>>[] calls =
        [
            () => h.Scheduler.EnqueueAsync(new Request(), o => o.WithRetries(-1), AbortToken),
            () =>
                h.Scheduler.EnqueueAsync<RequestlessJob>(o => o.WithRetryDelays(TimeSpan.FromSeconds(-1)), AbortToken),
            () => h.Scheduler.EnqueueAsync(new Request(), o => o.WithNodeDeathPolicy((NodeDeathPolicy)999), AbortToken),
        ];

        foreach (var call in calls)
        {
            await call.Should().ThrowAsync<ArgumentException>();
        }

        await h.Time.DidNotReceiveWithAnyArgs().AddAsync(default!, AbortToken);
    }

    [Fact]
    public async Task keyed_cancellation_forwards_a_known_scope_and_rejects_an_unknown_function()
    {
        var h = _CreateScheduler();
        var scope = new JobKeyScope(_Typed.FunctionName, "tenant");
        var key = new JobKey("invoice");

        await h.Scheduler.CancelKeyedAsync(scope, key, 7, AbortToken);
        await h.Time.Received(1).CancelKeyedAsync(scope, key, 7, AbortToken);

        var unknown = () => h.Scheduler.CancelKeyedAsync(new JobKeyScope("unknown.function"), key, 7, AbortToken);
        await unknown.Should().ThrowAsync<JobFunctionNotFoundException>();
        await h
            .Time.Received(1)
            .CancelKeyedAsync(Arg.Any<JobKeyScope>(), Arg.Any<JobKey>(), Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task recurring_facade_preserves_retry_precedence()
    {
        var policies = new JobSchedulingPolicies(
            new JobOptions { OnNodeDeath = NodeDeathPolicy.Skip },
            [],
            [],
            _Registry(
                byFunction: new(StringComparer.Ordinal)
                {
                    [_Typed.FunctionName] = p => p.Delayed(2, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5)),
                    [_Requestless.FunctionName] = p => p.Immediate(3),
                }
            )
        );
        var h = _CreateScheduler(policies);

        await h.Scheduler.ScheduleRecurringAsync(new Request(), "0 * * * * *", AbortToken);
        await h
            .Cron.Received(1)
            .AddAsync(
                Arg.Is<CronJobEntity>(j =>
                    j.Retries == 2
                    && j.OnNodeDeath == NodeDeathPolicy.Skip
                    && j.RetryDelays!.SequenceEqual(new[] { TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4) })
                ),
                AbortToken
            );

        await h.Scheduler.ScheduleRecurringAsync<RequestlessJob>("0 * * * * *", AbortToken);
        await h
            .Cron.Received(1)
            .AddAsync(
                Arg.Is<CronJobEntity>(j =>
                    j.Retries == 3
                    && j.RetryDelays!.SequenceEqual(new[] { TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero })
                ),
                AbortToken
            );

        await h.Scheduler.ScheduleRecurringAsync(
            new Request(),
            "0 * * * * *",
            new RecurringJobOptions
            {
                Retries = 0,
                RetryDelays = [],
                OnNodeDeath = NodeDeathPolicy.Retry,
            },
            AbortToken
        );
        await h
            .Cron.Received(1)
            .AddAsync(
                Arg.Is<CronJobEntity>(j =>
                    j.Retries == 0 && j.RetryDelays!.Length == 0 && j.OnNodeDeath == NodeDeathPolicy.Retry
                ),
                AbortToken
            );
    }

    [Fact]
    public void fluent_configuration_supports_typed_and_requestless_chaining()
    {
        var services = new ServiceCollection();
        services.AddHeadlessJobs(options =>
            options
                .ConfigureDefaults(j => j.WithNodeDeathPolicy(NodeDeathPolicy.Skip))
                .ConfigureJob<Request>(j => j.WithNodeDeathPolicy(NodeDeathPolicy.MarkFailed))
                .Tune(_Requestless.FunctionName, t => t.Options(j => j.WithNodeDeathPolicy(NodeDeathPolicy.Retry)))
                .DefaultFailurePolicy(p => p.Immediate(1))
                .Should()
                .BeSameAs(options)
        );
    }

    [Fact]
    public async Task fluent_configuration_snapshots_replacement_policies_and_isolates_hosts()
    {
        JobOptionsBuilder? retained = null;
        JobsOptionsBuilder? captured = null;
        var callbackCount = 0;
        await using var host = _CreateHost(options =>
        {
            captured = options;
            options.ConfigureDefaults(j => j.WithNodeDeathPolicy(NodeDeathPolicy.Retry));
            options.ConfigureDefaults(j => j.WithNodeDeathPolicy(NodeDeathPolicy.Skip));
            options.ConfigureJob<Request>(j => j.WithNodeDeathPolicy(NodeDeathPolicy.Skip));
            options.ConfigureJob<Request>(j =>
            {
                ++callbackCount;
                retained = j;
                j.WithNodeDeathPolicy(NodeDeathPolicy.MarkFailed);
            });
            options.DefaultFailurePolicy(p => p.Immediate(9));
            options.DefaultFailurePolicy(p => p.Immediate(3));
            options.Tune(_Requestless.FunctionName, t => t.FailurePolicy(p => p.Immediate(9)));
            options.Tune(_Requestless.FunctionName, t => t.FailurePolicy(p => p.Immediate(2)));
            retained!.WithNodeDeathPolicy(NodeDeathPolicy.Skip);
        });
        callbackCount.Should().Be(1);
        captured!.ConfigureDefaults(j => j.WithNodeDeathPolicy(NodeDeathPolicy.MarkFailed));
        captured.ConfigureJob<Request>(j => j.WithNodeDeathPolicy(NodeDeathPolicy.Retry));
        captured.DefaultFailurePolicy(p => p.Immediate(7));
        retained!.WithNodeDeathPolicy(NodeDeathPolicy.Retry);

        var typed = await host.GetTimeJobAsync(await host.Scheduler.EnqueueAsync(new Request(), AbortToken));
        typed.Retries.Should().Be(3);
        typed.RetryDelays.Should().Equal(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero);
        typed.OnNodeDeath.Should().Be(NodeDeathPolicy.MarkFailed);

        var requestless = await host.GetTimeJobAsync(await host.Scheduler.EnqueueAsync<RequestlessJob>(AbortToken));
        requestless.Retries.Should().Be(2);
        requestless.OnNodeDeath.Should().Be(NodeDeathPolicy.Skip);

        var call = await host.GetTimeJobAsync(
            await host.Scheduler.EnqueueAsync(new Request(), j => j.WithRetries(0), AbortToken)
        );
        call.Retries.Should().Be(0);

        await using var otherHost = _CreateHost(o => o.DefaultFailurePolicy(p => p.Immediate(1)));
        var other = await otherHost.GetTimeJobAsync(await otherHost.Scheduler.EnqueueAsync(new Request(), AbortToken));
        other.Retries.Should().Be(1);
        other.OnNodeDeath.Should().Be(NodeDeathPolicy.Retry);
    }

    [Fact]
    public async Task max_lateness_resolves_call_then_job_then_application_and_a_call_can_opt_out()
    {
        var policies = new JobSchedulingPolicies(
            new JobOptions { MaxLateness = TimeSpan.FromHours(1) },
            new() { [typeof(Request)] = new JobOptions { MaxLateness = TimeSpan.FromMinutes(10) } },
            [],
            _Registry()
        );
        var h = _CreateScheduler(policies);

        await h.Scheduler.EnqueueAsync<RequestlessJob>(AbortToken);
        h.LastTimeJob!.MaxLatenessTicks.Should().Be(TimeSpan.FromHours(1).Ticks);

        await h.Scheduler.EnqueueAsync(new Request(), AbortToken);
        h.LastTimeJob!.MaxLatenessTicks.Should().Be(TimeSpan.FromMinutes(10).Ticks);

        await h.Scheduler.EnqueueAsync(new Request(), o => o.WithMaxLateness(TimeSpan.FromSeconds(5)), AbortToken);
        h.LastTimeJob!.MaxLatenessTicks.Should().Be(TimeSpan.FromSeconds(5).Ticks);

        await h.Scheduler.EnqueueAsync(new Request(), o => o.WithoutMaxLateness(), AbortToken);
        h.LastTimeJob!.MaxLatenessTicks.Should().BeNull();
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(-1, false)]
    [InlineData(60, true)]
    public async Task invalid_max_lateness_is_rejected_before_anything_is_stored(int seconds, bool disabled)
    {
        var h = _CreateScheduler();

        var enqueue = () =>
            h.Scheduler.EnqueueAsync(
                new Request(),
                new JobOptions { MaxLateness = TimeSpan.FromSeconds(seconds), DisableMaxLateness = disabled },
                AbortToken
            );

        await enqueue.Should().ThrowAsync<ArgumentException>();
        h.LastTimeJob.Should().BeNull();
    }

    [Fact]
    public async Task workflow_max_lateness_applies_to_the_root_only()
    {
        var h = _CreateScheduler();
        var workflow = JobWorkflow.Start(new Request()).MaxLateness(TimeSpan.FromMinutes(3));
        workflow.Root.Then<RequestlessJob>();

        await h.Scheduler.EnqueueAsync(workflow.Build(), AbortToken);

        h.LastTimeJob!.MaxLatenessTicks.Should().Be(TimeSpan.FromMinutes(3).Ticks);
        h.LastTimeJob.Children.Should().ContainSingle().Which.MaxLatenessTicks.Should().BeNull();
    }

    [Fact]
    public void workflow_max_lateness_is_rejected_on_a_step_and_when_set_twice_on_the_root()
    {
        var onStep = JobWorkflow.Start(new Request());
        onStep.Root.Then<RequestlessJob>(new JobOptions { MaxLateness = TimeSpan.FromMinutes(1) });
        var twice = JobWorkflow
            .Start(new Request(), new JobOptions { MaxLateness = TimeSpan.FromMinutes(1) })
            .MaxLateness(TimeSpan.FromMinutes(2));

        onStep.Invoking(builder => builder.Build()).Should().Throw<InvalidOperationException>();
        twice.Invoking(builder => builder.Build()).Should().Throw<InvalidOperationException>();
    }

    [Theory]
    [InlineData("defaults")]
    [InlineData("request")]
    [InlineData("descriptor")]
    public async Task fluent_configuration_failures_leave_previous_policy_intact(string target)
    {
        await using var host = _CreateHost(options =>
        {
            Action<Action<JobOptionsBuilder>> configure = target switch
            {
                "defaults" => cb => options.ConfigureDefaults(cb),
                "request" => cb => options.ConfigureJob<Request>(cb),
                _ => cb => options.Tune(_Requestless.FunctionName, t => t.Options(cb)),
            };
            configure(j => j.WithNodeDeathPolicy(NodeDeathPolicy.Skip));

            Action<JobOptionsBuilder>[] invalid =
            [
                j => j.WithRetries(-1),
                j => j.WithRetryDelays(TimeSpan.FromSeconds(-1)),
                j => j.WithRetries(1),
                j => j.WithRetryDelays(TimeSpan.FromSeconds(1)),
                j => j.WithNodeDeathPolicy((NodeDeathPolicy)999),
                j => j.WithCorrelationId("correlation"),
                j => j.WithCausationId("causation"),
                j => j.WithDescription("invocation"),
                j => j.WithTenantId("tenant"),
                j => j.AsSystemJob(),
            ];
            foreach (var callback in invalid)
            {
                var act = () => configure(callback);
                act.Should().Throw<ArgumentException>();
            }

            var failure = new InvalidOperationException("callback failed");
            var throwing = () =>
                configure(j =>
                {
                    j.WithNodeDeathPolicy(NodeDeathPolicy.MarkFailed);
                    throw failure;
                });
            throwing.Should().Throw<InvalidOperationException>().Which.Should().BeSameAs(failure);

            var nullCallback = () => configure(null!);
            nullCallback.Should().Throw<ArgumentNullException>();

            Action nullOptions = target switch
            {
                "defaults" => () => options.ConfigureDefaults((JobOptions)null!),
                "request" => () => options.ConfigureJob<Request>((JobOptions)null!),
                _ => () => options.Tune(_Requestless.FunctionName, t => t.Options((JobOptions)null!)),
            };
            nullOptions.Should().Throw<ArgumentNullException>();
        });

        var id = target is "descriptor"
            ? await host.Scheduler.EnqueueAsync<RequestlessJob>(AbortToken)
            : await host.Scheduler.EnqueueAsync(new Request(), AbortToken);
        (await host.GetTimeJobAsync(id)).OnNodeDeath.Should().Be(NodeDeathPolicy.Skip);
    }

    [Theory]
    [InlineData("unknown-request")]
    [InlineData("unknown-descriptor")]
    [InlineData("duplicate-identity")]
    public async Task fluent_configuration_preserves_identity_validation_at_resolution(string target)
    {
        await using var host = _CreateHost(options =>
        {
            switch (target)
            {
                case "unknown-request":
                    options.ConfigureJob<string>(j => j.WithNodeDeathPolicy(NodeDeathPolicy.Skip));
                    break;
                case "unknown-descriptor":
                    options.Tune("tests.unknown", t => t.Options(j => j.WithNodeDeathPolicy(NodeDeathPolicy.Skip)));
                    break;
                default:
                    options.ConfigureJob<Request>(j => j.WithNodeDeathPolicy(NodeDeathPolicy.Skip));
                    options.Tune(_Typed.FunctionName, t =>
                        t.Options(j => j.WithNodeDeathPolicy(NodeDeathPolicy.MarkFailed))
                    );
                    break;
            }
        });

        var resolve = () => host.Provider.GetRequiredService<IJobScheduler>();
        resolve.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void fluent_descriptor_configuration_rejects_null_before_invoking_callback()
    {
        var services = new ServiceCollection();
        services.AddHeadlessJobs(options =>
        {
            var called = false;
            var configure = () => options.Tune(null!, _ => called = true);
            configure.Should().Throw<ArgumentNullException>();
            called.Should().BeFalse();
        });
    }

    [Fact]
    public async Task each_host_freezes_policies_and_requestless_config_survives_cron_projection()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        JobsOptionsBuilder? captured = null;
        services.AddHeadlessJobs(options =>
        {
            captured = options;
            options
                .DisableBackgroundServices()
                .ConfigureDefaults(new JobOptions { OnNodeDeath = NodeDeathPolicy.Skip });
        });
        captured!.ConfigureDefaults(new JobOptions { OnNodeDeath = NodeDeathPolicy.MarkFailed });
        services.AddSingleton(
            JobFunctionRegistryBuilder.Build(
                [
                    new KeyValuePair<string, JobFunctionRegistration>(
                        _Typed.FunctionName,
                        new()
                        {
                            CronExpression = "",
                            Priority = JobPriority.Normal,
                            MaxConcurrency = 0,
                            Delegate = (_, _, _) => Task.FromResult(Result.Success),
                        }
                    ),
                ],
                [],
                [new KeyValuePair<string, JobFunctionDescriptor>(_Typed.FunctionName, _Typed)]
            )
        );
        await using var provider = services.BuildServiceProvider();
        var id = await provider.GetRequiredService<IJobScheduler>().EnqueueAsync(new Request(), AbortToken);
        var stored = await provider.GetRequiredService<IJobPersistenceProvider>().GetTimeJobByIdAsync(id, AbortToken);
        stored!.OnNodeDeath.Should().Be(NodeDeathPolicy.Skip);

        var canonical = new JobFunctionDescriptor(_Requestless.FunctionName, null, "%Cron%", JobPriority.Normal, 0);
        var policies = new JobSchedulingPolicies(
            new JobOptions(),
            [],
            new(StringComparer.Ordinal)
            {
                [canonical.FunctionName] = new JobOptions { OnNodeDeath = NodeDeathPolicy.MarkFailed },
            },
            _Registry(byFunction: new(StringComparer.Ordinal) { [canonical.FunctionName] = p => p.Immediate(8) })
        );
        var projected = policies.Resolve(
            new JobFunctionDescriptor(_Requestless.FunctionName, null, "0 * * * * *", JobPriority.Normal, 0),
            null
        );
        projected.Retries.Should().Be(8);
        projected.OnNodeDeath.Should().Be(NodeDeathPolicy.MarkFailed);

        var other = new JobSchedulingPolicies(new JobOptions { OnNodeDeath = NodeDeathPolicy.Skip }, [], []);
        other.Resolve(_Typed, null).OnNodeDeath.Should().Be(NodeDeathPolicy.Skip);
        other.Resolve(_Typed, null).Retries.Should().Be(0);
    }

    [Fact]
    public void configuration_rejects_unknown_identity_invalid_retry_values_and_invocation_metadata()
    {
        var registry = JobFunctionRegistryBuilder.Build([], [], []);
        var invalidRequest = new JobSchedulingPolicies(
            new JobOptions(),
            new() { [typeof(Request)] = new JobOptions() },
            []
        );
        var invalidDescriptor = new JobSchedulingPolicies(
            new JobOptions(),
            [],
            new(StringComparer.Ordinal) { [_Requestless.FunctionName] = new JobOptions() }
        );
        var validateRequest = () => invalidRequest.Validate(registry);
        var validateDescriptor = () => invalidDescriptor.Validate(registry);
        validateRequest.Should().Throw<InvalidOperationException>();
        validateDescriptor.Should().Throw<InvalidOperationException>();

        JobOptions[] invalid =
        [
            new() { Retries = -1 },
            new() { RetryDelays = [TimeSpan.FromSeconds(-1)] },
            new() { Retries = 1 },
            new() { RetryDelays = [TimeSpan.FromSeconds(1)] },
            new() { OnNodeDeath = (NodeDeathPolicy)999 },
            new() { TenantId = "tenant" },
            new() { CorrelationId = "correlation" },
            new() { CausationId = "cause" },
            new() { IsSystemJob = true },
            new() { Description = "invocation" },
        ];
        foreach (var options in invalid)
        {
            var configure = () => JobOptionsRules.Snapshot(options);
            configure.Should().Throw<ArgumentException>();
        }
    }

    [Theory]
    [InlineData(-420, false)]
    [InlineData(-420, true)]
    [InlineData(330, false)]
    [InlineData(330, true)]
    public async Task explicit_offsets_survive_absolute_scheduling_and_every_chain_edge(
        int offsetMinutes,
        bool requestless
    )
    {
        var instant = new DateTimeOffset(2030, 3, 4, 5, 6, 7, TimeSpan.FromMinutes(offsetMinutes));
        var h = _CreateScheduler();
        await (
            requestless
                ? h.Scheduler.ScheduleAsync<RequestlessJob>(instant, AbortToken)
                : h.Scheduler.ScheduleAsync(new Request(), instant, AbortToken)
        );
        h.LastTimeJob!.ScheduledAt.Should().Be(instant);
        h.LastTimeJob.ScheduledAt.Value.Offset.Should().Be(TimeSpan.Zero);

        var chain = requestless
            ? JobWorkflow.Start<RequestlessJob>(instant)
            : JobWorkflow.Start(new Request(), instant);
        if (requestless)
        {
            chain.Root.Then<RequestlessJob>(instant);
            chain.Root.Catch<RequestlessJob>(instant);
        }
        else
        {
            chain.Root.Then(new Request(), instant);
            chain.Root.Catch(new Request(), instant);
        }

        await h.Scheduler.EnqueueAsync(chain.Build(), AbortToken);
        var captured = h.LastTimeJob!;
        captured.Children.Should().HaveCount(2);
        foreach (var node in captured.Children.Prepend(captured))
        {
            node.ScheduledAt.Should().Be(instant);
            node.ScheduledAt.Value.Offset.Should().Be(TimeSpan.Zero);
        }
    }

    private static JobFunctionRegistry _Registry(
        Action<FailurePolicyBuilder>? defaultPolicy = null,
        Dictionary<string, Action<FailurePolicyBuilder>>? byFunction = null
    )
    {
        return JobFunctionRegistryBuilder.Build([], [], []) with
        {
            DefaultFailurePolicy = defaultPolicy is null ? FailurePolicyDefinition.None : _Build(defaultPolicy),
            FailurePolicies = (byFunction ?? []).ToFrozenDictionary(
                pair => pair.Key,
                pair => _Build(pair.Value),
                StringComparer.Ordinal
            ),
        };

        static FailurePolicyDefinition _Build(Action<FailurePolicyBuilder> configure)
        {
            var builder = new FailurePolicyBuilder();
            configure(builder);
            return builder.Build();
        }
    }

    private static HostHarness _CreateHost(Action<JobsOptionsBuilder> configure, TimeProvider? clock = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        if (clock is not null)
        {
            services.AddSingleton(clock);
        }

        services.AddHeadlessJobs(options =>
        {
            options.DisableBackgroundServices();
            // The module's jobs state no policy, so a test that sets its own host default replaces this one.
            options.DefaultFailurePolicy<NoRetryFailurePolicy>().AddModule<DefaultsModule>();
            configure(options);
        });
        return new(services);
    }

    private sealed class HostHarness(ServiceCollection services) : IAsyncDisposable
    {
        public ServiceProvider Provider { get; } = services.BuildServiceProvider();

        public IJobScheduler Scheduler => Provider.GetRequiredService<IJobScheduler>();

        public IJobPersistenceProvider Store => Provider.GetRequiredService<IJobPersistenceProvider>();

        public async Task<TimeJobEntity> GetTimeJobAsync(Guid id) => (await Store.GetTimeJobByIdAsync(id, AbortToken))!;

        public ValueTask DisposeAsync() => Provider.DisposeAsync();
    }

    private sealed class DefaultsModule : IJobsModule
    {
        private DefaultsModule() { }

        static void IJobsModule.Register(JobsCatalogBuilder catalog)
        {
            JobFunctionDescriptor[] descriptors = [_Typed, _Requestless];
            catalog.AddFunctions(
                descriptors.ToDictionary(
                    d => d.FunctionName,
                    d => new JobFunctionRegistration
                    {
                        CronExpression = d.CronExpression,
                        Priority = JobPriority.Normal,
                        MaxConcurrency = 0,
                        Delegate = (_, _, _) => Task.FromResult(Result.Success),
                        JobType = d.RequestType is null ? typeof(RequestlessJob) : null,
                    },
                    StringComparer.Ordinal
                )
            );
            catalog.AddDescriptors(descriptors.ToDictionary(d => d.FunctionName, StringComparer.Ordinal));
        }
    }

    // Pins every typed job to one absolute instant, the way a business-hours middleware would move a delayed job.
    private sealed class AbsoluteTimeMiddlewareModule : IJobsModule
    {
        public static readonly DateTimeOffset ScheduledAt = new(2031, 3, 4, 5, 6, 7, TimeSpan.Zero);

        private AbsoluteTimeMiddlewareModule() { }

        static void IJobsModule.Register(JobsCatalogBuilder catalog) =>
            catalog.AddScheduleMiddleware(
                "Tests:AbsoluteTime",
                _Typed.FunctionName,
                JobMiddlewarePriority.Default,
                static (context, next, cancellationToken) =>
                {
                    ((TimeJobEntity)context.Job).ScheduledAt = ScheduledAt;
                    return next(cancellationToken);
                }
            );
    }

    private static SchedulerHarness _CreateScheduler(JobSchedulingPolicies? policies = null) => new(policies);

    private sealed class SchedulerHarness
    {
        public IJobScheduler Scheduler { get; }

        public ITimeJobManager Time { get; } = Substitute.For<ITimeJobManager>();

        public ICronJobManager Cron { get; } = Substitute.For<ICronJobManager>();

        public TimeJobEntity? LastTimeJob { get; private set; }

        public SchedulerHarness(JobSchedulingPolicies? policies)
        {
            Time.AddAsync(default!, AbortToken).ReturnsForAnyArgs(c => LastTimeJob = c.Arg<TimeJobEntity>());
            Time.AddAsync(default!, default, AbortToken).ReturnsForAnyArgs(c => LastTimeJob = c.Arg<TimeJobEntity>());
            Time.AddIdempotentAsync(default!, default!, default, default, AbortToken)
                .ReturnsForAnyArgs(c => LastTimeJob = c.Arg<TimeJobEntity>());
            Cron.AddAsync(default!, AbortToken).ReturnsForAnyArgs(c => c.Arg<CronJobEntity>());

            Scheduler = new JobScheduler(
                Time,
                Cron,
                type => type == typeof(Request) ? _Typed : null,
                name =>
                    string.Equals(name, _Typed.FunctionName, StringComparison.Ordinal) ? _Typed
                    : string.Equals(name, _Requestless.FunctionName, StringComparison.Ordinal) ? _Requestless
                    : null,
                Substitute.For<IInternalJobManager>(),
                Substitute.For<IJobsHostScheduler>(),
                descriptorByJobType: type => type == typeof(RequestlessJob) ? _Requestless : null,
                policies: policies
            );
        }
    }

    private sealed record Request;

    private sealed class RequestlessJob : Headless.Jobs.IJob
    {
        public ValueTask<Result> ExecuteAsync(Headless.Jobs.JobContext context, CancellationToken cancellationToken) =>
            ValueTask.FromResult(Result.Success);
    }
}
