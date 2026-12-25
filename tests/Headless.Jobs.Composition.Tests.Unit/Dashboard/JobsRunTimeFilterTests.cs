// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Dashboard;

/// <summary>
/// The Runs list's <c>from</c> and <c>before</c>, in the query and in the search body: a time with an offset names its
/// instant, and one without is UTC, never the server's own zone.
/// </summary>
[Collection(HostZoneCollection.Name)]
public sealed class JobsRunTimeFilterTests : TestBase
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 5, 12, 0, 0, TimeSpan.Zero));
    private readonly RecordingOperatorLog _log = new();
    private readonly HostZone _zone = new(HostZone.NewYork);

    protected override ValueTask DisposeAsyncCore()
    {
        _zone.Dispose();

        return base.DisposeAsyncCore();
    }

    [Theory]
    [InlineData("2026-11-05T12:00:00", "2026-11-05T12:00:01")]
    [InlineData("2026-11-05T12:00:00Z", "2026-11-05T12:00:01Z")]
    [InlineData("2026-11-05T14:00:00+02:00", "2026-11-05T14:00:01+02:00")]
    public async Task should_find_the_run_scheduled_in_the_window(string from, string before)
    {
        // given
        await using var app = await JobsDashboardHttpHost.StartAsync(_time, _log, AbortToken);
        using var client = JobsDashboardHttpHost.Client(app);
        var cookie = await JobsDashboardHttpHost.SignInAsync(client, "viewer", AbortToken);
        var store = app.Services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        var run = JobsModuleNode.IdleJob(_time.GetUtcNow());
        run.ScheduledAt = _time.GetUtcNow();
        run.CorrelationId = "order-42";
        var earlier = JobsModuleNode.IdleJob(_time.GetUtcNow());
        earlier.ScheduledAt = _time.GetUtcNow().AddHours(-5);
        earlier.CorrelationId = "order-42";
        await store.AddTimeJobsAsync([run, earlier], AbortToken);

        // when
        using var listed = await JobsDashboardHttpHost.GetAsync(
            client,
            $"{JobsDashboardHttpHost.Api}/runs?from={Uri.EscapeDataString(from)}&before={Uri.EscapeDataString(before)}",
            cookie,
            AbortToken
        );
        using var searched = await JobsDashboardHttpHost.PostAsync(
            client,
            JobsDashboardHttpHost.Api + "/runs/search",
            new
            {
                correlationId = "order-42",
                from,
                before,
            },
            cookie,
            AbortToken
        );

        // then
        foreach (var response in (HttpResponseMessage[])[listed, searched])
        {
            var body = await JobsDashboardHttpHost.ReadAsync(response, AbortToken);
            var item = body.GetProperty("items").EnumerateArray().Should().ContainSingle().Subject;
            item.GetProperty("id").GetGuid().Should().Be(run.Id);
            item.GetProperty("scheduledAt").GetString().Should().Be("2026-11-05T12:00:00+00:00");
        }
    }
}
