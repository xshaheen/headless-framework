// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Headless.Jobs;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class KeyedJobSchedulingTests : TestBase
{
    [Fact]
    public async Task in_memory_executes_the_shared_provider_matrix()
    {
        await using var provider = _Services().BuildServiceProvider();
        var store = provider.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        await JobsKeyedSchedulingScenarios.RunAsync(store, AbortToken);
        await using var model = new ParentMappingContext(
            new DbContextOptionsBuilder<ParentMappingContext>().UseSqlite("Data Source=:memory:").Options
        );
        await JobsKeyedSchedulingScenarios.RunParentAttachmentRejectionsAsync(
            store,
            provider.GetRequiredService<ITimeJobManager<TimeJobEntity>>(),
            (job, parentId) => model.Entry(job).Property(row => row.ParentId).CurrentValue = parentId,
            AbortToken
        );
        var futureParent = JobsKeyedSchedulingScenarios.Candidate();
        var orphan = JobsKeyedSchedulingScenarios.Candidate();
        model.Entry(orphan).Property(row => row.ParentId).CurrentValue = futureParent.Id;
        await store.AddTimeJobsAsync([orphan], AbortToken);
        var adoptChildren = async () =>
            await store.ScheduleKeyedTimeJobAsync(
                new JobKey("future-parent"),
                futureParent,
                cancellationToken: AbortToken
            );
        await adoptChildren.Should().ThrowAsync<NotSupportedException>().WithMessage("*JobWorkflow*");
        (await store.GetTimeJobByIdAsync(futureParent.Id, AbortToken)).Should().BeNull();
        (await store.GetTimeJobByIdAsync(orphan.Id, AbortToken)).Should().NotBeNull();
        await JobsKeyedSchedulingScenarios.RunClaimRacesAsync(
            store,
            async candidate =>
                (await store.QueueTimeJobsAsync([candidate], AbortToken).ToArrayAsync(AbortToken)).Length == 1,
            AbortToken
        );
        await JobsKeyedSchedulingScenarios.RunLegacyMutationRacesAsync(store, AbortToken);
    }

    private sealed class ParentMappingContext(DbContextOptions<ParentMappingContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.ApplyConfiguration(
                new TimeJobConfigurations<TimeJobEntity>(
                    HeadlessStorageDefaults.Schema,
                    HeadlessStorageNaming.ForProvider(Database.ProviderName)
                )
            );
    }

    [Theory]
    [InlineData("version")]
    [InlineData("payload")]
    [InlineData("due")]
    [InlineData("retries")]
    [InlineData("delays")]
    [InlineData("node-death")]
    [InlineData("all-policy")]
    public void fingerprint_changes_only_for_business_identity(string changed)
    {
        var original = JobsKeyedSchedulingScenarios.Candidate();
        var modified = JobsKeyedSchedulingScenarios.Candidate();
        switch (changed)
        {
            case "version":
                modified.ContractVersion = "2";
                break;
            case "payload":
                modified.Request = [1, 2, 4];
                break;
            case "due":
                modified.ScheduledAt = modified.ScheduledAt!.Value.AddTicks(10);
                break;
            case "retries":
                modified.Retries = 1;
                break;
            case "delays":
                modified.RetryDelays = [TimeSpan.FromSeconds(1)];
                break;
            case "node-death":
                modified.OnNodeDeath = NodeDeathPolicy.Skip;
                break;
            case "all-policy":
                modified.Retries = 4;
                modified.RetryDelays = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3)];
                modified.OnNodeDeath = NodeDeathPolicy.MarkFailed;
                break;
        }

        JobIntentFingerprint.Normalize(original);
        JobIntentFingerprint.Normalize(modified);
        var originalFingerprint = JobIntentFingerprint.Compute(original, JobIntentFingerprint.Algorithm);
        var modifiedFingerprint = JobIntentFingerprint.Compute(modified, JobIntentFingerprint.Algorithm);
        if (changed is "retries" or "delays" or "node-death" or "all-policy")
        {
            modifiedFingerprint.Should().Be(originalFingerprint);
        }
        else
        {
            modifiedFingerprint.Should().NotBe(originalFingerprint);
        }
    }

    [Fact]
    public void canonical_fingerprint_preserves_exact_bytes_and_common_time_precision()
    {
        var one = JobsKeyedSchedulingScenarios.Candidate();
        var two = JobsKeyedSchedulingScenarios.Candidate();
        two.ScheduledAt = new DateTimeOffset(2030, 1, 1, 5, 30, 0, TimeSpan.FromMinutes(330)).AddTicks(9);
        two.RetryDelays = [];
        two.TenantId = "other-tenant";
        two.CorrelationId = "other-root";
        two.Description = "other-display";
        JobIntentFingerprint.Normalize(one);
        JobIntentFingerprint.Normalize(two);
        one.ScheduledAt.Should().Be(two.ScheduledAt);
        // Independently packed length-prefixed UTF-8 tag/version, payload, and ticks (640290528000000000), hashed with Digest::SHA.
        JobIntentFingerprint.Algorithm.Should().Be("v1");
        JobIntentFingerprint
            .Compute(one, JobIntentFingerprint.Algorithm)
            .Should()
            .Be("9661891edb0607a98e98e31b8ad90bb9336f16558f2655e016f3359d63010f8d");
        JobIntentFingerprint
            .Compute(one, JobIntentFingerprint.Algorithm)
            .Should()
            .Be(JobIntentFingerprint.Compute(two, JobIntentFingerprint.Algorithm));
        one.Request = null;
        two.Request = [];
        JobIntentFingerprint
            .Compute(one, JobIntentFingerprint.Algorithm)
            .Should()
            .NotBe(JobIntentFingerprint.Compute(two, JobIntentFingerprint.Algorithm));
        var unknown = () => JobIntentFingerprint.Compute(one, "v99");
        unknown.Should().Throw<NotSupportedException>();
    }

    [Fact]
    public void fingerprint_of_a_time_with_an_offset_and_a_fraction_matches_the_stored_ones()
    {
        // given: 09:00:00.1234567 at +02:00
        var job = JobsKeyedSchedulingScenarios.Candidate();
        job.ScheduledAt = new DateTimeOffset(2027, 1, 10, 9, 0, 0, TimeSpan.FromHours(2)).AddTicks(1_234_567);

        // when
        JobIntentFingerprint.Normalize(job);
        var fingerprint = JobIntentFingerprint.Compute(job, JobIntentFingerprint.Algorithm);

        // then: the value rows already hold for this instant, computed when the time was a UTC DateTime
        job.ScheduledAt.Value.UtcTicks.Should().Be(639_351_612_001_234_560);
        fingerprint.Should().Be("c10067cf294e06e07ba9425ce0dffe8c93ba1ad05301152d7c10fb1ae6e43bec");
    }

    [Theory]
    [InlineData(JobStatus.InProgress)]
    [InlineData(JobStatus.Succeeded)]
    public void comparison_ignores_policy_without_mutating_either_row(JobStatus status)
    {
        var current = JobsKeyedSchedulingScenarios.Candidate();
        current.Retries = 3;
        current.RetryDelays = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5)];
        current.OnNodeDeath = NodeDeathPolicy.Skip;
        JobIntentFingerprint.Normalize(current);
        current.FingerprintAlgorithm = JobIntentFingerprint.Algorithm;
        current.IntentFingerprint = "9661891edb0607a98e98e31b8ad90bb9336f16558f2655e016f3359d63010f8d";
        JobIntentFingerprint.Compute(current, JobIntentFingerprint.Algorithm).Should().Be(current.IntentFingerprint);
        current.Status = status;
        current.Lease = TestLeases.Held("node@incarnation", expiresAt: null);
        current.RetryCount = 2;
        current.ScheduledAt = current.ScheduledAt!.Value.AddHours(1);
        current.Request = [9];

        var candidate = JobsKeyedSchedulingScenarios.Candidate();
        candidate.Retries = 7;
        candidate.RetryDelays = [TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(13)];
        candidate.OnNodeDeath = NodeDeathPolicy.MarkFailed;
        JobIntentFingerprint.Normalize(candidate);
        var currentSnapshot = current.Clone();
        var candidateSnapshot = candidate.Clone();
        var currentDelays = current.RetryDelays;
        var candidateDelays = candidate.RetryDelays;
        var currentRequest = current.Request;
        var candidateRequest = candidate.Request;

        JobIntentFingerprint.Matches(candidate, current).Should().BeTrue();

        current.Should().BeEquivalentTo(currentSnapshot);
        candidate.Should().BeEquivalentTo(candidateSnapshot);
        current.RetryDelays.Should().BeSameAs(currentDelays);
        candidate.RetryDelays.Should().BeSameAs(candidateDelays);
        current.Request.Should().BeSameAs(currentRequest);
        candidate.Request.Should().BeSameAs(candidateRequest);
    }

    [Fact]
    public void comparison_rejects_unknown_stored_algorithms()
    {
        var candidate = JobsKeyedSchedulingScenarios.Candidate();
        JobIntentFingerprint.Normalize(candidate);
        var current = candidate.Clone();
        current.FingerprintAlgorithm = "v99";
        var compare = () => JobIntentFingerprint.Matches(candidate, current);
        compare.Should().Throw<NotSupportedException>();
    }

    [Fact]
    public async Task scheduler_normalizes_absolute_offsets_and_exposes_generation_fences()
    {
        var descriptor = new JobFunctionDescriptor("deadline", null, "", JobPriority.Normal, 0);
        var services = _Services();
        services.AddSingleton(
            JobFunctionRegistryBuilder.Build(
                [
                    new KeyValuePair<string, JobFunctionRegistration>(
                        "deadline",
                        new()
                        {
                            CronExpression = "",
                            Priority = JobPriority.Normal,
                            MaxConcurrency = 0,
                            Delegate = (_, _, _) => Task.CompletedTask,
                            JobType = typeof(DeadlineJob),
                        }
                    ),
                ],
                [],
                [new KeyValuePair<string, JobFunctionDescriptor>("deadline", descriptor)]
            )
        );
        await using var provider = services.BuildServiceProvider();
        var scheduler = provider.GetRequiredService<IJobScheduler>();
        var key = new JobKey("facade");
        var due = new DateTimeOffset(2030, 1, 1, 5, 30, 0, TimeSpan.FromMinutes(330)).AddTicks(9);
        var created = await scheduler.ScheduleKeyedAsync<DeadlineJob>(key, due, cancellationToken: AbortToken);
        var observed = await scheduler.ScheduleKeyedAsync<DeadlineJob>(
            key,
            due.ToUniversalTime(),
            new JobOptions { Description = "new description" },
            AbortToken
        );
        observed.Disposition.Should().Be(JobScheduleDisposition.Existing);
        observed.RunId.Should().Be(created.RunId);
        var replaced = await scheduler.ReplaceKeyedAsync<DeadlineJob>(
            key,
            1,
            due.AddMinutes(1),
            cancellationToken: AbortToken
        );
        replaced.Disposition.Should().Be(JobScheduleDisposition.Replaced);
        (await scheduler.CancelKeyedAsync(new JobKeyScope("deadline"), key, 1, AbortToken))
            .Disposition.Should()
            .Be(JobScheduleDisposition.StaleGeneration);
        var store = provider.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        var persisted = await store.GetTimeJobByIdAsync(replaced.RunId!.Value, AbortToken);
        persisted!.ScheduledAt!.Value.UtcTicks.Should().Be(due.AddMinutes(1).UtcTicks / 10 * 10);
        var dto = JobsKeyedSchedulingScenarios.Candidate([9]);
        dto.Id = persisted.Id;
        var manager = provider.GetRequiredService<ITimeJobManager<TimeJobEntity>>();
        var update = await manager.UpdateAsync(dto, AbortToken);
        update.IsSucceeded.Should().BeFalse();
    }

    [Fact]
    public async Task keyed_chains_are_rejected_before_the_manager()
    {
        await using var provider = _Services().BuildServiceProvider();
        var scheduler = provider.GetRequiredService<IJobScheduler>();
        var chain = JobWorkflow.Start(new ChainRequest()).Build();
        var schedule = async () =>
            await scheduler.ScheduleKeyedAsync(
                new JobKey("chain"),
                chain,
                new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero),
                cancellationToken: AbortToken
            );
        await schedule.Should().ThrowAsync<NotSupportedException>().WithMessage("*JobWorkflow*");
        var replace = async () =>
            await scheduler.ReplaceKeyedAsync(
                new JobKey("chain"),
                1,
                chain,
                new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero),
                cancellationToken: AbortToken
            );
        await replace.Should().ThrowAsync<NotSupportedException>().WithMessage("*JobWorkflow*");
    }

    [Fact]
    public async Task schedule_policy_changes_preserve_captured_policy_after_the_pipeline()
    {
        var retryPolicy = 2;
        var middleware = new JobScheduleMiddlewareRegistration(
            "keyed-policy",
            "deadline",
            0,
            (context, next, cancellationToken) =>
            {
                var row = (TimeJobEntity)context.Job;
                row.Retries = retryPolicy;
                row.ScheduledAt = row.ScheduledAt!.Value.AddMinutes(1).AddTicks(1);
                return next(cancellationToken);
            }
        );
        {
            var descriptor = new JobFunctionDescriptor("deadline", null, "", JobPriority.Normal, 0);
            var services = _Services();
            services.AddSingleton(
                JobFunctionRegistryBuilder.Build(
                    [
                        new KeyValuePair<string, JobFunctionRegistration>(
                            "deadline",
                            new()
                            {
                                CronExpression = "",
                                Priority = JobPriority.Normal,
                                MaxConcurrency = 0,
                                Delegate = (_, _, _) => Task.CompletedTask,
                                JobType = typeof(DeadlineJob),
                            }
                        ),
                    ],
                    [],
                    [new KeyValuePair<string, JobFunctionDescriptor>("deadline", descriptor)]
                ) with
                {
                    Middleware = JobMiddlewarePipeline.Create([middleware], []),
                }
            );
            await using var provider = services.BuildServiceProvider();
            var scheduler = provider.GetRequiredService<IJobScheduler>();
            var key = new JobKey("policy");
            var due = new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero).AddTicks(9);
            var created = await scheduler.ScheduleKeyedAsync<DeadlineJob>(key, due, cancellationToken: AbortToken);
            var store = provider.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
            var persisted = await store.GetTimeJobByIdAsync(created.RunId!.Value, AbortToken);
            persisted!.Retries.Should().Be(2);
            persisted.ScheduledAt.Should().Be(due.AddMinutes(1).AddTicks(1));
            (await scheduler.ScheduleKeyedAsync<DeadlineJob>(key, due, cancellationToken: AbortToken))
                .Disposition.Should()
                .Be(JobScheduleDisposition.Existing);
            retryPolicy = 3;
            (await scheduler.ScheduleKeyedAsync<DeadlineJob>(key, due, cancellationToken: AbortToken))
                .Disposition.Should()
                .Be(JobScheduleDisposition.Existing);
            var observed = await store.GetTimeJobByIdAsync(created.RunId.Value, AbortToken);
            observed!.Retries.Should().Be(2);
            observed.IntentFingerprint.Should().Be(persisted.IntentFingerprint);
            observed.FingerprintAlgorithm.Should().Be("v1");
            observed.Generation.Should().Be(created.Generation);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData(" padded")]
    [InlineData("padded ")]
    [InlineData("bad\nkey")]
    public void invalid_identity_is_rejected_without_lossy_normalization(string value)
    {
        var key = () => new JobKey(value);
        key.Should().Throw<ArgumentException>();
        var scope = () => new JobKeyScope("deadline", value);
        scope.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void identity_rejects_invalid_unicode_and_bounds_utf16_units()
    {
        var invalid = () => new JobKey(new string('\ud800', 1));
        invalid.Should().Throw<ArgumentException>();
        var oversized = () => new JobKey(new string('x', 201));
        oversized.Should().Throw<ArgumentException>();
        new JobKey(new string('x', 200)).Value.Should().HaveLength(200);
    }

    private sealed record ChainRequest;

    private static ServiceCollection _Services()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessJobs(options => options.DisableBackgroundServices());
        return services;
    }

    [Fact]
    public async Task concurrent_identical_schedules_share_one_retained_generation()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessJobs(options => options.DisableBackgroundServices());
        await using var provider = services.BuildServiceProvider();
        var persistence = provider.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        var jobs = Enumerable
            .Range(0, 8)
            .Select(_ => new TimeJobEntity
            {
                Id = Guid.NewGuid(),
                Function = "deadline",
                ContractVersion = "1",
                ScheduledAt = new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero),
                Request = [1, 2, 3],
            });

        var results = await Task.WhenAll(
            jobs.Select(job =>
                persistence.ScheduleKeyedTimeJobAsync(
                    new JobKey("invoice-42"),
                    job,
                    expectedGeneration: null,
                    AbortToken
                )
            )
        );

        results.Count(result => result.Disposition == JobScheduleDisposition.Created).Should().Be(1);
        results.Count(result => result.Disposition == JobScheduleDisposition.Existing).Should().Be(7);
        results.Select(result => result.RunId).Distinct().Should().ContainSingle();
        results.Should().OnlyContain(result => result.Generation == 1);
    }

    private sealed class DeadlineJob : Headless.Jobs.IJob
    {
        public ValueTask ExecuteAsync(Headless.Jobs.JobContext context, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;
    }
}
