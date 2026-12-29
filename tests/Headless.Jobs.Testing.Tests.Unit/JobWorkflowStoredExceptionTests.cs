// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Jobs.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using GeneratedFixture = Headless.Jobs.GeneratedDiscoveryFixture;

namespace Tests;

/// <summary>
/// The exception a failed run stores, taken from the real dispatch path of a job the module generator compiled, so the
/// frames are the ones the runtime writes.
/// </summary>
public sealed class JobWorkflowStoredExceptionTests : TestBase
{
    [Fact]
    public async Task should_store_the_job_frames_without_the_dispatch_frames_and_keep_the_fingerprint()
    {
        // given
        await using var harness = JobWorkflowTestHarness
            .Create()
            .ConfigureServices(services =>
            {
                services.AddSingleton<GeneratedFixture.DiscoveryProbe>();
                services.AddModule<GeneratedFixture.DiscoveryModule>();
            })
            .Build();
        var failure = new InvalidOperationException("boom");
        harness.Services.GetRequiredService<GeneratedFixture.DiscoveryProbe>().Failure = failure;

        // when
        var id = await harness.Scheduler.EnqueueAsync(new GeneratedFixture.DiscoveryRequest("42"), AbortToken);
        await harness.RunUntilIdleAsync(cancellationToken: AbortToken);

        // then
        var persistence = harness.Services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        var job = await persistence.GetTimeJobByIdAsync(id, AbortToken);
        using var detail = JsonDocument.Parse(job!.ExceptionMessage!);
        var frames = detail
            .RootElement.GetProperty("StackTrace")
            .GetString()!
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        frames.Should().HaveCount(2);
        frames[0].Should().StartWith($"at {typeof(GeneratedFixture.DiscoveryProbe).FullName}.RecordExecution");
        frames[1].Should().StartWith($"at {typeof(GeneratedFixture.DiscoveryJobs).FullName}.ExecuteAsync");
        job.FailureFingerprint.Should().Be(FailureFingerprint.Compute(failure));
    }
}
