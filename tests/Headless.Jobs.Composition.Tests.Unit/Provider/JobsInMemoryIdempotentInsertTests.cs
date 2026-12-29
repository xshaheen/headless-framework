// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Jobs;
using Headless.Jobs.Provider;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Provider;

/// <summary>
/// An idempotent insert into the in-memory store reserves its key only for a job that was stored, and fills in the
/// caller's entity as the relational store does.
/// </summary>
public sealed class JobsInMemoryIdempotentInsertTests : TestBase
{
    private const string _Key = "order-17";
    private static readonly TimeSpan _Window = TimeSpan.FromDays(1);
    private static readonly DateTimeOffset _Now = new(2026, 11, 5, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task should_store_the_retried_job_when_the_first_attempt_was_refused()
    {
        // given
        var store = _CreateStore();
        var refused = _CreateJob();
        refused.Children = [_CreateJob(function: " child")];
        var firstAttempt = async () =>
            await store.AddIdempotentTimeJobAsync(refused, _Key, _Window, seeder: null, AbortToken);
        await firstAttempt.Should().ThrowAsync<ArgumentException>();
        var retried = _CreateJob();

        // when
        var result = await store.AddIdempotentTimeJobAsync(retried, _Key, _Window, seeder: null, AbortToken);

        // then
        result.Created.Should().BeTrue();
        result.JobId.Should().Be(retried.Id);
        (await store.GetTimeJobByIdAsync(retried.Id, AbortToken)).Should().NotBeNull();
        (await store.GetTimeJobByIdAsync(refused.Id, AbortToken)).Should().BeNull();
    }

    [Fact]
    public async Task should_store_the_retried_job_when_the_first_id_was_taken()
    {
        // given
        var store = _CreateStore();
        var stored = _CreateJob();
        await store.AddTimeJobsAsync([stored], AbortToken);
        var colliding = _CreateJob();
        colliding.Id = stored.Id;
        var firstAttempt = async () =>
            await store.AddIdempotentTimeJobAsync(colliding, _Key, _Window, seeder: null, AbortToken);
        await firstAttempt.Should().ThrowAsync<InvalidOperationException>();
        var retried = _CreateJob();

        // when
        var result = await store.AddIdempotentTimeJobAsync(retried, _Key, _Window, seeder: null, AbortToken);

        // then
        result.Created.Should().BeTrue();
        result.JobId.Should().Be(retried.Id);
    }

    [Fact]
    public async Task should_give_each_job_its_own_id_when_the_caller_sets_none()
    {
        // given
        var store = _CreateStore();
        var first = _CreateJob();
        var second = _CreateJob();
        first.Id = Guid.Empty;
        second.Id = Guid.Empty;

        // when
        var firstResult = await store.AddIdempotentTimeJobAsync(first, "a", _Window, seeder: null, AbortToken);
        var secondResult = await store.AddIdempotentTimeJobAsync(second, "b", _Window, seeder: null, AbortToken);

        // then
        firstResult.Created.Should().BeTrue();
        secondResult.Created.Should().BeTrue();
        first.Id.Should().NotBeEmpty().And.Be(firstResult.JobId);
        second.Id.Should().NotBeEmpty().And.Be(secondResult.JobId).And.NotBe(first.Id);
        (await store.GetTimeJobByIdAsync(second.Id, AbortToken)).Should().NotBeNull();
    }

    [Fact]
    public async Task should_put_the_stored_id_on_the_callers_job_when_the_key_is_taken()
    {
        // given
        var store = _CreateStore();
        var winner = _CreateJob();
        await store.AddIdempotentTimeJobAsync(winner, _Key, _Window, seeder: null, AbortToken);
        var repeated = _CreateJob();

        // when
        var result = await store.AddIdempotentTimeJobAsync(repeated, _Key, _Window, seeder: null, AbortToken);

        // then
        result.Created.Should().BeFalse();
        repeated.Id.Should().Be(winner.Id);
    }

    [Fact]
    public async Task should_leave_the_callers_job_unchanged_when_the_insert_is_refused()
    {
        // given
        var store = _CreateStore();
        var refused = _CreateJob();
        refused.Id = Guid.Empty;
        refused.Children = [_CreateJob(function: " child")];

        // when
        var act = async () => await store.AddIdempotentTimeJobAsync(refused, _Key, _Window, _InOneHour, AbortToken);

        // then
        await act.Should().ThrowAsync<ArgumentException>();
        refused.Id.Should().BeEmpty();
        refused.ScheduledAt.Should().BeNull();
    }

    [Fact]
    public async Task should_put_the_id_and_the_due_time_on_the_callers_job_when_it_is_stored()
    {
        // given
        var store = _CreateStore();
        var job = _CreateJob();
        job.Id = Guid.Empty;

        // when
        var result = await store.AddIdempotentTimeJobAsync(job, _Key, _Window, _InOneHour, AbortToken);

        // then
        job.Id.Should().Be(result.JobId);
        job.ScheduledAt.Should().Be(_Now.AddHours(1));
        var stored = await store.GetTimeJobByIdAsync(result.JobId, AbortToken);
        stored!.ScheduledAt.Should().Be(_Now.AddHours(1));
    }

    [Fact]
    public async Task should_leave_callers_children_unchanged_when_the_insert_is_refused()
    {
        // given
        var store = _CreateStore();
        var validChild = _CreateJob(function: "orders.child");
        validChild.RunCondition = RunCondition.OnSuccess;
        var invalidChild = _CreateJob(function: " orders.invalid");
        invalidChild.RunCondition = RunCondition.OnSuccess;
        var refused = _CreateJob();
        refused.Id = Guid.Empty;
        refused.Children = [validChild, invalidChild];

        // when
        var act = async () => await store.AddIdempotentTimeJobAsync(refused, _Key, _Window, _InOneHour, AbortToken);

        // then
        await act.Should().ThrowAsync<ArgumentException>();
        refused.Id.Should().BeEmpty();
        refused.ScheduledAt.Should().BeNull();
        validChild.ScheduledAt.Should().BeNull();
        validChild.ParentId.Should().BeNull();
        validChild.Parent.Should().BeNull();
    }

    [Fact]
    public async Task should_propagate_seeded_due_time_to_children_without_pointing_parent_to_clone()
    {
        // given
        var store = _CreateStore();
        var child = _CreateJob(function: "orders.child");
        child.RunCondition = RunCondition.OnSuccess;
        var job = _CreateJob();
        job.Id = Guid.Empty;
        job.Children = [child];

        // when
        var result = await store.AddIdempotentTimeJobAsync(job, _Key, _Window, _InOneHour, AbortToken);

        // then
        result.Created.Should().BeTrue();
        job.Id.Should().Be(result.JobId);
        job.ScheduledAt.Should().Be(_Now.AddHours(1));
        child.ScheduledAt.Should().Be(_Now.AddHours(1));
        child.ParentId.Should().Be(job.Id);
        child.Parent.Should().BeNull();
        var storedChild = await store.GetTimeJobByIdAsync(child.Id, AbortToken);
        storedChild.Should().NotBeNull();
        storedChild!.ScheduledAt.Should().Be(_Now.AddHours(1));
        storedChild.ParentId.Should().Be(job.Id);
    }

    [Fact]
    public async Task should_reject_caller_supplied_workflow_metadata_even_on_a_dedup_hit()
    {
        // given: an active reservation already exists for _Key
        var store = _CreateStore();
        var winner = _CreateJob();
        var first = await store.AddIdempotentTimeJobAsync(winner, _Key, _Window, seeder: null, AbortToken);
        first.Created.Should().BeTrue();

        var withWorkflowId = _CreateJob();
        var originalWorkflowJobId = withWorkflowId.Id;
        withWorkflowId.WorkflowId = Guid.NewGuid();

        var withStepName = _CreateJob();
        var originalStepJobId = withStepName.Id;
        withStepName.StepName = "step-1";

        var withChildMetadata = _CreateJob();
        var originalChildJobId = withChildMetadata.Id;
        var child = _CreateJob();
        child.ResultName = "result-1";
        withChildMetadata.Children = [child];

        var withCompletionChild = _CreateJob();
        withCompletionChild.Children = [_CreateJob(function: JobContract.WorkflowCompletionFunction)];

        // when
        var actWorkflowId = () =>
            store.AddIdempotentTimeJobAsync(withWorkflowId, _Key, _Window, seeder: null, AbortToken);
        var actStepName = () => store.AddIdempotentTimeJobAsync(withStepName, _Key, _Window, seeder: null, AbortToken);
        var actChildMetadata = () =>
            store.AddIdempotentTimeJobAsync(withChildMetadata, _Key, _Window, seeder: null, AbortToken);
        var actCompletionChild = () =>
            store.AddIdempotentTimeJobAsync(withCompletionChild, _Key, _Window, seeder: null, AbortToken);

        // then
        await actWorkflowId.Should().ThrowAsync<InvalidOperationException>();
        await actStepName.Should().ThrowAsync<InvalidOperationException>();
        await actChildMetadata.Should().ThrowAsync<InvalidOperationException>();
        await actCompletionChild.Should().ThrowAsync<InvalidOperationException>();
        withWorkflowId.Id.Should().Be(originalWorkflowJobId);
        withStepName.Id.Should().Be(originalStepJobId);
        withChildMetadata.Id.Should().Be(originalChildJobId);
    }

    [Fact]
    public async Task should_reject_cyclic_time_job_chain_with_seeder_in_idempotent_insert()
    {
        // given: a cyclic child tree passed with a non-null seeder
        var store = _CreateStore();
        var root = _CreateJob();
        var child = _CreateJob();
        child.Children = [root];
        root.Children = [child];

        // when
        var act = () => store.AddIdempotentTimeJobAsync(root, _Key, _Window, _InOneHour, AbortToken);

        // then: throws JobValidationException instead of looping forever in TimeJobDueTimeSeeding.Apply
        await act.Should().ThrowAsync<JobValidationException>();
    }

    private static DateTimeOffset? _InOneHour(BaseJobEntity job, DateTimeOffset storeNow) => storeNow.AddHours(1);

    private static TimeJobEntity _CreateJob(string function = "orders.export") =>
        new()
        {
            Id = Guid.NewGuid(),
            Function = function,
            Request = [],
        };

    private static JobsInMemoryPersistenceProvider _CreateStore()
    {
        using var services = new ServiceCollection()
            .AddSingleton<TimeProvider>(new FakeTimeProvider(_Now))
            .AddSingleton<IGuidGenerator>(new SequentialGuidGenerator(SequentialGuidType.Version7))
            .BuildServiceProvider();

        return new JobsInMemoryPersistenceProvider(services);
    }
}
