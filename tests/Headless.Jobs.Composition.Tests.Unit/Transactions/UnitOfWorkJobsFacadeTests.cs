// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using System.Runtime.CompilerServices;
using Headless.Jobs;
using Headless.Testing.Tests;
using NSubstitute;

namespace Tests.Transactions;

/// <summary>
/// The jobs facades on a unit of work: they carry only operations that join the unit, and every one passes its arguments
/// to the bound receiver unchanged.
/// </summary>
public sealed class UnitOfWorkJobsFacadeTests : TestBase
{
    public static TheoryData<Type, string[]> Facades =>
        new()
        {
            {
                typeof(UnitOfWorkJobs),
                [
                    "CancelKeyedAsync",
                    "EnqueueAsync",
                    "ReplaceKeyedAsync",
                    "ScheduleAfterAsync",
                    "ScheduleAsync",
                    "ScheduleKeyedAsync",
                    "ScheduleRecurringAsync",
                    "SignalAsync",
                ]
            },
            {
                typeof(UnitOfWorkTimeJobs<TimeJobEntity>),
                ["AddAsync", "AddBatchAsync", "AddIdempotentAsync", "CancelKeyedAsync", "ScheduleKeyedAsync"]
            },
            { typeof(UnitOfWorkCronJobs<CronJobEntity>), ["AddAsync", "AddBatchAsync"] },
        };

    [Theory]
    [MemberData(nameof(Facades))]
    public void should_expose_no_operation_that_commits_on_its_own(Type facade, string[] members)
    {
        _Operations(facade)
            .Select(method => method.Name)
            .Distinct(StringComparer.Ordinal)
            .Should()
            .BeEquivalentTo(members);
        facade
            .GetInterfaces()
            .Should()
            .BeEmpty("an interface would let a caller pass the injected scheduler as the unit's");
    }

    [Fact]
    public async Task should_pass_every_schedule_to_the_bound_scheduler_unchanged()
    {
        var scheduler = Substitute.For<IJobScheduler>();

        await _AssertEveryOperationForwardsAsync(new UnitOfWorkJobs(scheduler), scheduler);
    }

    [Fact]
    public async Task should_pass_every_time_job_write_to_the_bound_manager_unchanged()
    {
        var manager = Substitute.For<ITimeJobManager<TimeJobEntity>>();

        await _AssertEveryOperationForwardsAsync(new UnitOfWorkTimeJobs<TimeJobEntity>(manager), manager);
    }

    [Fact]
    public async Task should_pass_every_cron_job_write_to_the_bound_manager_unchanged()
    {
        var manager = Substitute.For<ICronJobManager<CronJobEntity>>();

        await _AssertEveryOperationForwardsAsync(new UnitOfWorkCronJobs<CronJobEntity>(manager), manager);
    }

    [Fact]
    public async Task should_build_the_options_of_each_callback_overload_once_and_pass_them_on()
    {
        // given
        var scheduler = Substitute.For<IJobScheduler>();
        var jobs = new UnitOfWorkJobs(scheduler);
        var dueAt = new DateTimeOffset(2100, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var delay = TimeSpan.FromMinutes(5);
        var calls = 0;

        void configure(JobOptionsBuilder options)
        {
            calls++;
            options.WithTenantId("tenant-a");
        }

        // when
        await jobs.EnqueueAsync("request", configure, AbortToken);
        await jobs.EnqueueAsync<PlainJob>(configure, AbortToken);
        await jobs.ScheduleAsync("request", dueAt, configure, AbortToken);
        await jobs.ScheduleAsync<PlainJob>(dueAt, configure, AbortToken);
        await jobs.ScheduleAfterAsync("request", delay, configure, AbortToken);
        await jobs.ScheduleAfterAsync<PlainJob>(delay, configure, AbortToken);

        // then
        calls.Should().Be(6);
        await scheduler.Received(1).EnqueueAsync("request", _TenantOptions(), AbortToken);
        await scheduler.Received(1).EnqueueAsync<PlainJob>(_TenantOptions(), AbortToken);
        await scheduler.Received(1).ScheduleAsync("request", dueAt, _TenantOptions(), AbortToken);
        await scheduler.Received(1).ScheduleAsync<PlainJob>(dueAt, _TenantOptions(), AbortToken);
        await scheduler.Received(1).ScheduleAfterAsync("request", delay, _TenantOptions(), AbortToken);
        await scheduler.Received(1).ScheduleAfterAsync<PlainJob>(delay, _TenantOptions(), AbortToken);
    }

    [Fact]
    public void should_reject_a_date_time_on_every_overload_that_takes_an_instant()
    {
        // A DateTime converts to DateTimeOffset implicitly, so without the guards a wall-clock time would compile.
        var jobs = new UnitOfWorkJobs(Substitute.For<IJobScheduler>());
        var guards = _Methods(typeof(UnitOfWorkJobs)).Where(_IsGuard).ToArray();

        guards.Should().HaveCount(12);

        foreach (var guard in guards)
        {
            guard.GetCustomAttribute<ObsoleteAttribute>()!.IsError.Should().BeTrue();

            var method = _Close(guard);
            var act = () => method.Invoke(jobs, _Arguments(method));

            act.Should().Throw<TargetInvocationException>().WithInnerException<NotSupportedException>();
        }
    }

    private static JobOptions _TenantOptions() => Arg.Is<JobOptions>(options => options.TenantId == "tenant-a");

    private static async Task _AssertEveryOperationForwardsAsync(object facade, object receiver)
    {
        foreach (var operation in _Operations(facade.GetType()))
        {
            var method = _Close(operation);
            var arguments = _Arguments(method);
            receiver.ClearReceivedCalls();

            await (Task)method.Invoke(facade, arguments)!;

            var call = receiver.ReceivedCalls().Should().ContainSingle().Which;
            call.GetMethodInfo().Name.Should().Be(operation.Name);
            call.GetMethodInfo().GetGenericArguments().Should().Equal(method.GetGenericArguments());
            call.GetArguments().Should().Equal(arguments, Equals, operation.ToString());
        }
    }

    private static IEnumerable<MethodInfo> _Operations(Type facade) => _Methods(facade).Where(x => !_IsGuard(x));

    private static MethodInfo[] _Methods(Type facade) =>
        facade.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);

    private static bool _IsGuard(MethodInfo method) => method.IsDefined(typeof(ObsoleteAttribute));

    private static MethodInfo _Close(MethodInfo method) =>
        method.IsGenericMethodDefinition
            ? method.MakeGenericMethod(
                method.GetGenericArguments()[0].GetGenericParameterConstraints().Contains(typeof(IJob))
                    ? typeof(PlainJob)
                    : typeof(string)
            )
            : method;

    /// <summary>A distinct value per parameter, so a swapped pair of arguments fails the comparison.</summary>
    private static object[] _Arguments(MethodInfo method) =>
        [
            .. method
                .GetParameters()
                .Select(
                    (parameter, index) =>
                        (Nullable.GetUnderlyingType(parameter.ParameterType) ?? parameter.ParameterType) switch
                        {
                            var type when type == typeof(string) => $"argument-{index}",
                            var type when type == typeof(long) => index + 1L,
                            var type when type == typeof(TimeSpan) => TimeSpan.FromMinutes(index + 1),
                            var type when type == typeof(DateTime) => DateTime.UnixEpoch,
                            var type when type == typeof(DateTimeOffset) => DateTimeOffset.UnixEpoch.AddDays(index),
                            var type when type == typeof(CancellationToken) => (object)AbortToken,
                            var type => RuntimeHelpers.GetUninitializedObject(type),
                        }
                ),
        ];

    private sealed class PlainJob : IJob
    {
        public ValueTask ExecuteAsync(JobContext context, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;
    }
}
