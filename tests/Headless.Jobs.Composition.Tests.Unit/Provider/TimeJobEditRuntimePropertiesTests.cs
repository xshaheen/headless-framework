// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Headless.Fencing;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Jobs.Provider;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Provider;

/// <summary>
/// The relational store protects the columns in <see cref="TimeJobEditGuard.RuntimeProperties"/> from an edit by
/// name, while the in-memory store copies them from the stored row by hand. The two lists must name the same columns,
/// or the stores disagree about what an edit may write.
/// </summary>
public sealed class TimeJobEditRuntimePropertiesTests : TestBase
{
    private static readonly DateTimeOffset _Now = new(2026, 06, 17, 12, 00, 00, TimeSpan.Zero);

    // Scheduling captures these once; an edit keeps them as well, though they are not run state.
    private static readonly string[] _Lineage =
    [
        nameof(BaseJobEntity.TenantId),
        nameof(BaseJobEntity.Culture),
        nameof(BaseJobEntity.UICulture),
        nameof(BaseJobEntity.CorrelationId),
        nameof(BaseJobEntity.CausationId),
        nameof(TimeJobEntity.TraceParent),
    ];

    // The store stamps the change marker on every write, an edit included, so the caller's value never lands; it is
    // not run state, and the relational store overwrites it in the statement rather than through the guard list.
    private static readonly string[] _StoreStamped = [nameof(BaseJobEntity.ChangedAt)];

    // Resolved once at enqueue, so an edit cannot widen or narrow the window a run is judged by.
    private static readonly string[] _FixedAtEnqueue = [nameof(TimeJobEntity.MaxLatenessTicks)];

    // Identity, graph shape, validated or reference-typed members, and the keyed-job metadata an ordinary edit
    // rejects outright, none of which an edit test can vary freely.
    private static readonly string[] _NotVaried =
    [
        nameof(TimeJobEntity.Id),
        nameof(TimeJobEntity.Function),
        nameof(TimeJobEntity.ContractVersion),
        nameof(TimeJobEntity.ParentId),
        nameof(TimeJobEntity.WorkflowId),
        nameof(TimeJobEntity.JoinId),
        nameof(TimeJobEntity.JoinPolicy),
        nameof(TimeJobEntity.AuthoredScheduledAt),
        nameof(TimeJobEntity.StepName),
        nameof(TimeJobEntity.ResultName),
        nameof(TimeJobEntity.ResultVersion),
        nameof(TimeJobEntity.DecisionPath),
        nameof(TimeJobEntity.DeclaredDecisionPaths),
        nameof(TimeJobEntity.SignalName),
        nameof(TimeJobEntity.SignalVersion),
        nameof(TimeJobEntity.SignalOccurrence),
        nameof(TimeJobEntity.WaitTimeoutTicks),
        nameof(TimeJobEntity.HasDirectWaitChild),
        nameof(TimeJobEntity.HasStaticCompensation),
        nameof(TimeJobEntity.CompensationForStepId),
        nameof(TimeJobEntity.CompensationOrdinal),
        nameof(TimeJobEntity.CompensationRound),
        nameof(TimeJobEntity.CompensationAttemptTimeoutTicks),
        nameof(TimeJobEntity.Parent),
        nameof(TimeJobEntity.Children),
        nameof(TimeJobEntity.Request),
        nameof(TimeJobEntity.RetryDelays),
        nameof(TimeJobEntity.BusinessKey),
        nameof(TimeJobEntity.IntentFingerprint),
        nameof(TimeJobEntity.FingerprintAlgorithm),
        nameof(TimeJobEntity.Generation),
        nameof(TimeJobEntity.IsCurrentGeneration),
        // The in-memory store's copies do not carry it, so a read never shows the stored value.
        nameof(BaseJobEntity.IsSystemJob),
    ];

    [Fact]
    public async Task should_keep_exactly_the_guard_runtime_properties_and_lineage_when_an_edit_lands()
    {
        var provider = _CreateProvider();
        var job = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "fn",
            Status = JobStatus.Idle,
            ScheduledAt = _Now.AddMinutes(10),
            UpdatedAt = _Now,
        };
        await provider.AddTimeJobsAsync([job], AbortToken);

        var copy = (await provider.GetTimeJobByIdAsync(job.Id, AbortToken))!;
        // The store may keep the caller's instance, so remember what the edit asked for before it runs.
        var requested = new Dictionary<PropertyInfo, object>();
        foreach (var property in _VariableProperties())
        {
            requested[property] = _DifferentValue(property.PropertyType, property.GetValue(copy));
            property.SetValue(copy, requested[property]);
        }

        (await provider.UpdateTimeJobsAsync([copy], AbortToken)).Should().Be(1);

        var stored = (await provider.GetTimeJobByIdAsync(job.Id, AbortToken))!;
        var keptFromStore = requested
            .Where(pair => !Equals(pair.Key.GetValue(stored), pair.Value))
            .Select(pair => pair.Key.Name);

        keptFromStore
            .Should()
            .BeEquivalentTo(
                TimeJobEditGuard.RuntimeProperties.Concat(_Lineage).Concat(_StoreStamped).Concat(_FixedAtEnqueue)
            );
    }

    [Fact]
    public async Task should_not_persist_transient_is_system_job_on_time_or_cron_jobs()
    {
        var provider = _CreateProvider();
        var timeJob = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "fn",
            Status = JobStatus.Idle,
            ScheduledAt = _Now.AddMinutes(10),
            UpdatedAt = _Now,
            IsSystemJob = true,
        };
        var cronJob = new CronJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "cron-fn",
            Expression = "* * * * *",
            IsSystemJob = true,
        };

        await provider.AddTimeJobsAsync([timeJob], AbortToken);
        await provider.InsertCronJobsAsync([cronJob], AbortToken);
        var occurrence = new CronJobOccurrenceEntity
        {
            Id = Guid.NewGuid(),
            CronJobId = cronJob.Id,
            ScheduledAt = _Now.AddMinutes(1),
            CreatedAt = _Now,
            UpdatedAt = _Now,
        };
        await provider.InsertCronJobOccurrencesAsync([occurrence], AbortToken);

        var loadedOccurrence = (await provider.GetCronJobOccurrenceByIdAsync(occurrence.Id, AbortToken))!;
        var listedOccurrence = (
            await provider.GetAllCronJobOccurrencesAsync(x => x.Id == occurrence.Id, AbortToken)
        ).Single();
        var loadedTimeJob = (await provider.GetTimeJobByIdAsync(timeJob.Id, AbortToken))!;
        var loadedCronJob = (await provider.GetCronJobByIdAsync(cronJob.Id, AbortToken))!;
        var listedCronJob = (await provider.GetCronJobsAsync(x => x.Id == cronJob.Id, AbortToken)).Single();
        var pagedCronJob = (
            await provider.GetCronJobsPaginatedAsync(x => x.Id == cronJob.Id, 1, 10, AbortToken)
        ).Items.Single();
        var expressionCronJob = (await provider.GetAllCronJobExpressionsAsync(AbortToken)).Single(x =>
            x.Id == cronJob.Id
        );

        loadedOccurrence.CronJob.IsSystemJob.Should().BeFalse("an occurrence read copies its definition");
        listedOccurrence.CronJob.IsSystemJob.Should().BeFalse("an occurrence read copies its definition");

        loadedTimeJob.IsSystemJob.Should().BeFalse("IsSystemJob is a transient schedule-time flag ignored by EF Core");
        loadedCronJob.IsSystemJob.Should().BeFalse("IsSystemJob is a transient schedule-time flag ignored by EF Core");
        listedCronJob.IsSystemJob.Should().BeFalse("IsSystemJob is a transient schedule-time flag ignored by EF Core");
        pagedCronJob.IsSystemJob.Should().BeFalse("IsSystemJob is a transient schedule-time flag ignored by EF Core");
        expressionCronJob
            .IsSystemJob.Should()
            .BeFalse("IsSystemJob is a transient schedule-time flag ignored by EF Core");
    }

    private static IEnumerable<PropertyInfo> _VariableProperties()
    {
        return typeof(TimeJobEntity)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(property =>
                property.GetSetMethod(nonPublic: true) is not null
                && !_NotVaried.Contains(property.Name, StringComparer.Ordinal)
            );
    }

    private static object _DifferentValue(Type type, object? current)
    {
        var target = Nullable.GetUnderlyingType(type) ?? type;

        object candidate = target switch
        {
            _ when target == typeof(string) => "changed",
            _ when target == typeof(Guid) => Guid.NewGuid(),
            _ when target == typeof(int) => 7,
            _ when target == typeof(long) => 7L,
            _ when target == typeof(double) => 42.5,
            _ when target == typeof(bool) => current is not true,
            _ when target == typeof(DateTimeOffset) => new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero),
            _ when target == typeof(DateTimeOffset) => new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero),
            _ when target == typeof(RowLeaseSnapshot) => new RowLeaseSnapshot(
                Generation: 7,
                RowLeaseState.Active,
                new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero),
                Holder: "changed",
                TakeoverCount: 3
            ),
            _ when target.IsEnum => Enum.GetValues(target).Cast<object>().First(value => !value.Equals(current)),
            _ => throw new InvalidOperationException($"Add a changed value for {type} to this test."),
        };

        if (Equals(candidate, current))
        {
            throw new InvalidOperationException($"The changed value for {type} equals the stored one.");
        }

        return candidate;
    }

    private static JobsInMemoryPersistenceProvider _CreateProvider()
    {
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(new FakeTimeProvider(_Now));
        services.AddHeadlessGuidGenerator();
        services.AddSingleton(new SchedulerOptionsBuilder { NodeId = "node-a" });

        return new JobsInMemoryPersistenceProvider(services.BuildServiceProvider());
    }
}
