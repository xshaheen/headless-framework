// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests;

/// <summary>
/// Cross-provider conformance for persisted job culture: <c>Culture</c> and <c>UICulture</c> survive insert,
/// ordinary updates (which cannot overwrite them on time jobs), direct and fallback claim projections, native cron
/// occurrence materialization, on-demand run-now occurrences, and dashboard run summaries.
/// </summary>
public abstract class JobsCultureConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, IJobsCoordinationFixture
{
    private const string _Culture = "fr-FR";
    private const string _UICulture = "ar-EG";
    private const string _UpdatedCulture = "de-DE";
    private const string _UpdatedUICulture = "ja-JP";

    [Fact]
    public virtual async Task time_job_culture_survives_insert_update_claim_and_dashboard_read()
    {
        var ct = AbortToken;
        await fixture.ResetDatabaseAsync(ct);
        using var host = fixture.BuildHost("culture-time");
        await JobsCoordinationFixtureExtensions.CreateJobsSchemaAsync(host, ct);
        await host.StartAsync(ct);

        try
        {
            var persistence = _Persistence(host);
            var now = host.Services.GetRequiredService<TimeProvider>().GetUtcNow();
            var job = new TimeJobEntity
            {
                Id = Guid.NewGuid(),
                Function = "culture-time-fn",
                ExecutionTime = now.UtcDateTime,
                Culture = _Culture,
                UICulture = _UICulture,
            };
            await persistence.AddTimeJobsAsync([job], ct);

            var loaded = (await persistence.GetTimeJobByIdAsync(job.Id, ct))!;
            loaded.Culture.Should().Be(_Culture);
            loaded.UICulture.Should().Be(_UICulture);

            // An ordinary update must not overwrite the scheduling culture.
            loaded.Description = "edited";
            loaded.Culture = _UpdatedCulture;
            loaded.UICulture = _UpdatedUICulture;
            (await persistence.UpdateTimeJobsAsync([loaded], ct)).Should().Be(1);

            var afterEdit = (await persistence.GetTimeJobByIdAsync(job.Id, ct))!;
            afterEdit.Description.Should().Be("edited");
            afterEdit.Culture.Should().Be(_Culture);
            afterEdit.UICulture.Should().Be(_UICulture);

            var summary = (await persistence.GetJobRunAsync(job.Id, ct))!;
            summary.Culture.Should().Be(_Culture);
            summary.UICulture.Should().Be(_UICulture);

            var claimed = (await persistence.AcquireImmediateTimeJobsAsync([job.Id], ct))
                .Should()
                .ContainSingle()
                .Subject;
            claimed.Culture.Should().Be(_Culture);
            claimed.UICulture.Should().Be(_UICulture);
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public virtual async Task cron_definition_culture_flows_to_materialized_and_run_now_occurrences()
    {
        var ct = AbortToken;
        await fixture.ResetDatabaseAsync(ct);
        using var host = fixture.BuildHost("culture-cron");
        await JobsCoordinationFixtureExtensions.CreateJobsSchemaAsync(host, ct);
        await host.StartAsync(ct);

        try
        {
            var persistence = _Persistence(host);
            var definition = new CronJobEntity
            {
                Id = Guid.NewGuid(),
                Function = "culture-cron-fn",
                Expression = "* * * * *",
                Culture = _Culture,
                UICulture = _UICulture,
            };
            await persistence.InsertCronJobsAsync([definition], ct);

            var executionTime = new DateTime(2035, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var materialized = (
                await persistence
                    .QueueCronJobOccurrencesAsync(
                        (
                            executionTime,
                            [
                                new JobManagerDispatchContext(definition.Id)
                                {
                                    FunctionName = definition.Function,
                                    Expression = definition.Expression,
                                    ScheduleRevision = definition.ScheduleRevision,
                                    OnNodeDeath = NodeDeathPolicy.Retry,
                                },
                            ]
                        ),
                        ct
                    )
                    .ToArrayAsync(ct)
            )
                .Should()
                .ContainSingle()
                .Subject;

            materialized.Culture.Should().Be(_Culture);
            materialized.UICulture.Should().Be(_UICulture);

            var summary = (await persistence.GetJobRunAsync(materialized.Id, ct))!;
            summary.Culture.Should().Be(_Culture);
            summary.UICulture.Should().Be(_UICulture);

            var now = host.Services.GetRequiredService<TimeProvider>().GetUtcNow();
            var runNow = new CronJobOccurrenceEntity<CronJobEntity>
            {
                Id = Guid.NewGuid(),
                CronJobId = definition.Id,
                ExecutionTime = now.UtcDateTime,
            };
            await persistence.InsertRunNowCronJobOccurrenceAsync(runNow, ct);

            var storedRunNow = (await persistence.GetAllCronJobOccurrencesAsync(x => x.Id == runNow.Id, ct)).Single();
            storedRunNow.Culture.Should().Be(_Culture);
            storedRunNow.UICulture.Should().Be(_UICulture);

            // Atomic cron definition update persists new culture values.
            var edited = new CronJobEntity
            {
                Id = definition.Id,
                Function = definition.Function,
                Expression = definition.Expression,
                Culture = _UpdatedCulture,
                UICulture = _UpdatedUICulture,
            };
            var updated = await persistence.UpdateCronJobsAtomicallyAsync(
                [
                    new CronJobAtomicUpdate<CronJobEntity>(
                        edited,
                        definition.ScheduleRevision,
                        NextOccurrenceFactory: null
                    ),
                ],
                now,
                ct
            );
            updated.Should().ContainSingle();
            var reloadedDef = (await persistence.GetCronJobByIdAsync(definition.Id, ct))!;
            reloadedDef.Culture.Should().Be(_UpdatedCulture);
            reloadedDef.UICulture.Should().Be(_UpdatedUICulture);
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    private static IJobPersistenceProvider<TimeJobEntity, CronJobEntity> _Persistence(IHost host) =>
        host.Services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
}
