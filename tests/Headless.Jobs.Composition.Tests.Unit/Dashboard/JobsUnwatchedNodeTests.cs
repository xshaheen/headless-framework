// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Threading.Channels;
using Headless.Dashboard;
using Headless.Jobs;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Dashboard;

/// <summary>
/// The read-backs a node makes for the runs it changes, on a real host with the shell's own event publisher: none while
/// no stream is open, one per change while one is, and a stream that resumes after the node was unwatched refetches.
/// </summary>
public sealed class JobsUnwatchedNodeTests : TestBase
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 5, 9, 0, 0, TimeSpan.Zero));
    private readonly ReadBackObserver _reads = new();

    [Fact]
    public async Task should_read_back_only_the_runs_that_change_after_the_first_stream_opened()
    {
        // given: runs that fail on a node nobody watches
        await using var app = await _StartAsync();
        await _FailRunAsync(app);
        await _FailRunAsync(app);
        using var client = app.GetTestClient();
        await using var stream = await _OpenAsync(client);

        // when
        var watched = await _FailRunAsync(app);

        // then: the read-backs keep their order, so an earlier run's would have come first
        (await _reads.NextAsync(AbortToken)).Should().Be(watched);
    }

    [Fact]
    public async Task should_read_back_nothing_between_the_last_close_and_the_reconnect_which_refetches()
    {
        // given
        await using var app = await _StartAsync();
        using var client = app.GetTestClient();
        string lastSeen;

        await using (var first = await _OpenAsync(client))
        {
            lastSeen = first.LastEventId;
            await _reads.ReaderStarted.Bounded();
            var watched = await _FailRunAsync(app);
            (await _reads.NextAsync(AbortToken)).Should().Be(watched);
        }

        await _reads.ReaderStopped.Bounded();

        // when: a run fails while the browser is away
        await _FailRunAsync(app);
        await using var reconnected = await _OpenAsync(client, lastSeen);
        var next = await reconnected.NextEventTypeAsync(AbortToken).Bounded();
        var live = await _FailRunAsync(app);

        // then
        next.Should().Be("reset", "the page must refetch the run that failed while nobody watched");
        (await _reads.NextAsync(AbortToken)).Should().Be(live);
    }

    private async Task<WebApplication> _StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder(
            new WebApplicationOptions { EnvironmentName = Headless.EnvironmentNames.Test }
        );
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<TimeProvider>(_time);
        builder.Services.AddHeadlessJobs(jobs => jobs.DisableBackgroundServices().AddModule<DashboardTestJobs>());
        builder.Services.AddHeadlessDashboard(dashboard => dashboard.WithNoAuth().AddJobs());
        InterceptedJobsDashboardBackend.Replace(builder.Services, _reads.Wrap);

        var app = builder.Build();
        app.MapHeadlessDashboard();
        await app.StartAsync(AbortToken);

        return app;
    }

    // Fails a run the way the executor does: through the job managers, which notify the dashboard after the write.
    private async Task<Guid> _FailRunAsync(WebApplication app)
    {
        var store = app.Services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        var job = JobsModuleNode.IdleJob(_time.GetUtcNow());
        await store.AddTimeJobsAsync([job], AbortToken);
        var claimed = (await store.AcquireImmediateTimeJobsAsync([job.Id], AbortToken))
            .Should()
            .ContainSingle()
            .Subject;
        var failure = new JobExecutionState
        {
            FunctionName = JobsModuleNode.Charge,
            JobId = job.Id,
            Type = JobType.TimeJob,
            ClaimOwner = claimed.Lease.Holder!,
            ClaimGeneration = claimed.Lease.Generation,
        }.SetProperty(x => x.Status, JobStatus.Failed);
        (await app.Services.GetRequiredService<IInternalJobManager>().UpdateTickerAsync(failure, AbortToken))
            .Should()
            .Be(1);

        return job.Id;
    }

    private static async Task<OpenStream> _OpenAsync(HttpClient client, string? lastEventId = null)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            new Uri("/headless/api/stream?topics=jobs.run", UriKind.Relative)
        );

        if (lastEventId is not null)
        {
            request.Headers.TryAddWithoutValidation("Last-Event-ID", lastEventId);
        }

        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, AbortToken);
        response.EnsureSuccessStatusCode();
        var stream = new OpenStream(response, new StreamReader(await response.Content.ReadAsStreamAsync(AbortToken)));
        (await stream.NextEventTypeAsync(AbortToken).Bounded()).Should().Be("subscribed");

        return stream;
    }

    /// <summary>One open stream, read event by event.</summary>
    private sealed class OpenStream(HttpResponseMessage response, StreamReader reader) : IAsyncDisposable
    {
        public string LastEventId { get; private set; } = string.Empty;

        public async Task<string> NextEventTypeAsync(CancellationToken cancellationToken)
        {
            string? type = null;

            while (await reader.ReadLineAsync(cancellationToken) is { } line)
            {
                if (line.Length == 0 && type is not null)
                {
                    return type;
                }

                if (line.StartsWith("event:", StringComparison.Ordinal))
                {
                    type = line["event:".Length..].Trim();
                }
                else if (line.StartsWith("id:", StringComparison.Ordinal))
                {
                    LastEventId = line["id:".Length..].Trim();
                }
            }

            throw new InvalidOperationException("The stream ended before the next event.");
        }

        public ValueTask DisposeAsync()
        {
            reader.Dispose();
            response.Dispose();

            return ValueTask.CompletedTask;
        }
    }

    /// <summary>
    /// Reports each run the node reads back by id, in order, and when the stream's change reader started and stopped.
    /// </summary>
    private sealed class ReadBackObserver
    {
        private readonly Channel<Guid> _runs = Channel.CreateUnbounded<Guid>();
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task ReaderStarted => _started.Task;

        public Task ReaderStopped => _stopped.Task;

        public async Task<Guid> NextAsync(CancellationToken cancellationToken) =>
            await _runs.Reader.ReadAsync(cancellationToken).AsTask().Bounded();

        public IJobsDashboardReaderWriter Wrap(JobsDashboardBackend<TimeJobEntity, CronJobEntity> inner)
        {
            return InterceptedJobsDashboardBackend.Wrap(inner, (method, arguments, proceed) =>
            {
                if (string.Equals(method, nameof(IJobsDashboardReader.GetRunAsync), StringComparison.Ordinal))
                {
                    _runs.Writer.TryWrite((Guid)arguments[0]!);
                }
                else if (
                    string.Equals(
                        method,
                        nameof(IJobsDashboardReader.GetChangeStartCursorAsync),
                        StringComparison.Ordinal
                    )
                )
                {
                    // The reader cancels its token when the node's last stream closes.
                    ((CancellationToken)arguments[0]!).Register(() => _stopped.TrySetResult());
                    _started.TrySetResult();
                }

                return proceed();
            });
        }
    }
}
