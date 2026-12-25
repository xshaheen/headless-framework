// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Jobs;
using Headless.Jobs.Instrumentation;
using Headless.Jobs.Managers;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Execution;

/// <summary>
/// A stored request that cannot be read stays unreadable, so the run fails on its first attempt. Everything else a run
/// can fail with keeps its retries: a store that could not be reached, and a handler that throws the same exception
/// types itself.
/// </summary>
public sealed class UnreadableJobRequestTests : TestBase
{
    private const string _Function = "typed-function";
    private const int _Retries = 3;
    private static readonly DateTimeOffset _ScheduledAt = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly JobFunctionRegistry _Registry = JobFunctionRegistryBuilder.Build([], [], []);

    private readonly IJobPersistenceProvider<FakeTimeJob, FakeCronJob> _store = Substitute.For<
        IJobPersistenceProvider<FakeTimeJob, FakeCronJob>
    >();
    private readonly List<JobExhaustedContext> _exhausted = [];
    private int _attempts;

    public sealed class FakeTimeJob : TimeJobEntity<FakeTimeJob>;

    public sealed class FakeCronJob : CronJobEntity;

    public sealed record SampleRequest(int Value);

    public static TheoryData<byte[], bool, Type> UnreadablePayloads { get; } =
        new()
        {
            { "{ not json"u8.ToArray(), false, typeof(JsonException) },
            { """{"Value":"text"}"""u8.ToArray(), false, typeof(JsonException) },
            { [], false, typeof(JsonException) },
            // Written without compression, read by a host that expects it.
            { """{"Value":1}"""u8.ToArray(), true, typeof(InvalidOperationException) },
            // The signature that marks a compressed payload, behind bytes that are not one.
            { [1, 2, 3, 4, 0x1f, 0x8b, 0x08, 0x00], true, typeof(InvalidDataException) },
        };

    [Theory]
    [MemberData(nameof(UnreadablePayloads))]
    public async Task should_fail_a_time_job_on_its_first_attempt_when_the_stored_request_is_unreadable(
        byte[] payload,
        bool gzip,
        Type expected
    )
    {
        _store.GetTimeJobRequestAsync(Guid.Empty, AbortToken).ReturnsForAnyArgs(payload);

        var job = await _RunAsync(JobType.TimeJob, gzip: gzip);

        _attempts.Should().Be(1);
        job.Status.Should().Be(JobStatus.Failed);
        job.RetryCount.Should().Be(0);
        _exhausted.Should().ContainSingle().Which.Exception.Should().BeOfType(expected);
    }

    [Fact]
    public async Task should_fail_a_cron_occurrence_on_its_first_attempt_when_the_stored_request_is_unreadable()
    {
        _store.GetCronJobOccurrenceRequestAsync(Guid.Empty, AbortToken).ReturnsForAnyArgs("{ not json"u8.ToArray());

        var job = await _RunAsync(JobType.CronJobOccurrence);

        _attempts.Should().Be(1);
        job.Status.Should().Be(JobStatus.Failed);
    }

    [Fact]
    public async Task should_fail_on_the_first_attempt_when_the_read_failure_is_wrapped_on_its_way_out()
    {
        _store.GetTimeJobRequestAsync(Guid.Empty, AbortToken).ReturnsForAnyArgs("{ not json"u8.ToArray());

        // Execute middleware may translate what the job throws.
        var job = await _RunAsync(JobType.TimeJob, async (read, _) =>
        {
            try
            {
                await read();
            }
            catch (JsonException e)
            {
                throw new AggregateException(new InvalidOperationException("translated", e));
            }
        });

        _attempts.Should().Be(1);
        job.Status.Should().Be(JobStatus.Failed);
    }

    [Fact]
    public async Task should_keep_retrying_when_the_store_cannot_be_read()
    {
        _store
            .GetTimeJobRequestAsync(Guid.Empty, AbortToken)
            .ReturnsForAnyArgs<byte[]>(_ => throw new InvalidOperationException("store unavailable"));

        var job = await _RunAsync(JobType.TimeJob);

        _attempts.Should().Be(1 + _Retries);
        job.RetryCount.Should().Be(_Retries);
    }

    [Fact]
    public async Task should_keep_retrying_when_the_handler_throws_a_json_exception_itself()
    {
        _StoreReadableRequest();

        var job = await _RunAsync(JobType.TimeJob, async (read, _) =>
        {
            await read();
            throw new JsonException("the partner API answered with malformed JSON");
        });

        _attempts.Should().Be(1 + _Retries);
        job.RetryCount.Should().Be(_Retries);
    }

    [Fact]
    public async Task should_keep_retrying_when_the_job_handles_the_unreadable_request_and_then_fails_otherwise()
    {
        _store.GetTimeJobRequestAsync(Guid.Empty, AbortToken).ReturnsForAnyArgs("{ not json"u8.ToArray());

        var job = await _RunAsync(JobType.TimeJob, async (read, attempt) =>
        {
            await _IgnoreJsonExceptionAsync(read);

            if (attempt == 1)
            {
                throw new TimeoutException("a dependency timed out");
            }
        });

        _attempts.Should().Be(2);
        job.Status.Should().Be(JobStatus.Succeeded);
    }

    private static async Task _IgnoreJsonExceptionAsync(Func<Task> read)
    {
        try
        {
            await read();
        }
        catch (JsonException)
        {
            // The job has a fallback for a request it cannot read.
        }
    }

    private void _StoreReadableRequest()
    {
        var payload = JobsHelper.CreateJobRequest(new SampleRequest(7), JobsRequestSerializationOptions.Default);
        _store.GetTimeJobRequestAsync(Guid.Empty, AbortToken).ReturnsForAnyArgs(payload);
    }

    // Runs one job through the real executor and the real request reader over a substitute store. The body gets the
    // generated delegate's request read and the attempt number; without one the job only reads its request.
    private async Task<JobExecutionState> _RunAsync(
        JobType type,
        Func<Func<Task>, int, Task>? body = null,
        bool gzip = false
    )
    {
        var clock = new FakeTimeProvider();
        var reader = new InternalJobsManager<FakeTimeJob, FakeCronJob>(
            _store,
            clock,
            Substitute.For<IJobsNotificationHubSender>(),
            new CronScheduleCache(TimeZoneInfo.Utc),
            NullLogger<InternalJobsManager<FakeTimeJob, FakeCronJob>>.Instance,
            new JobsRequestSerializationOptions { UseGZipCompression = gzip },
            Substitute.For<IGuidGenerator>(),
            Substitute.For<IServiceProvider>(),
            new SchedulerOptionsBuilder()
        );
        var manager = Substitute.For<IInternalJobManager>();
        manager.RenewLeaseAsync(default!, AbortToken).ReturnsForAnyArgs(Task.FromResult(JobLeaseRenewalResult.Active));
        manager.UpdateTickerAsync(default!, AbortToken).ReturnsForAnyArgs(Task.FromResult(1));
        manager
            .GetRequestAsync<SampleRequest>(default!, AbortToken)
            .ReturnsForAnyArgs(call =>
                reader.GetRequestAsync<SampleRequest>(call.Arg<JobContext>(), call.Arg<CancellationToken>())
            );
        await using var services = new ServiceCollection().AddSingleton(manager).BuildServiceProvider();

        var handler = new JobsExecutionTaskHandler(
            services,
            clock,
            Substitute.For<IJobsInstrumentation>(),
            manager,
            _Registry,
            new JobsExecutionCancellationRegistry(),
            new SchedulerOptionsBuilder(),
            NullLogger<JobsExecutionTaskHandler>.Instance,
            new JobsFunctionTagBound(_Registry),
            retryOptions: new JobsRetryOptions
            {
                OnExhausted = (context, _) =>
                {
                    _exhausted.Add(context);
                    return Task.CompletedTask;
                },
            }
        );
        var job = new JobExecutionState
        {
            JobId = Guid.NewGuid(),
            FunctionName = _Function,
            Type = type,
            ScheduledAt = _ScheduledAt,
            Retries = _Retries,
            RetryDelays = [TimeSpan.Zero],
            Status = JobStatus.Queued,
            CachedDelegate = async (_, context, cancellationToken) =>
            {
                var attempt = ++_attempts;
                Task read() => JobsRequestProvider.GetRequestAsync<SampleRequest>(context, cancellationToken);
                await (body?.Invoke(read, attempt) ?? read());
            },
        };

        await handler.ExecuteTaskAsync(job, isDue: false, cancellationToken: AbortToken);

        return job;
    }
}
