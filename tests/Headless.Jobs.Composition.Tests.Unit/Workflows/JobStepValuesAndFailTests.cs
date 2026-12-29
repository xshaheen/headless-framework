// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text;
using Headless.Jobs;
using Headless.Jobs.Internal;
using Headless.Jobs.Provider;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Workflows;

public sealed class JobStepValuesAndFailTests : TestBase
{
    private sealed record PayloadA(string Name);

    private sealed record PayloadB(int Value);

    private sealed record SampleResult(string Text);

    [Fact]
    public void keys_and_value_types_enforce_contract_rules_and_try_get_value()
    {
        var stepKey = new JobStepKey<SampleResult>("orders.reserve", "v1");
        stepKey.Name.Should().Be("orders.reserve");
        stepKey.Version.Should().Be("v1");

        var cpKey = new JobCheckpointKey<SampleResult>("cursor", "v1");
        cpKey.Name.Should().Be("cursor");
        cpKey.Version.Should().Be("v1");

        var invalidName = () => new JobStepKey<SampleResult>(" bad ", "v1");
        invalidName.Should().Throw<ArgumentException>();

        var invalidVersion = () => new JobCheckpointKey<SampleResult>("ok", "");
        invalidVersion.Should().Throw<ArgumentException>();

        var available = JobValue<SampleResult>.Available(new SampleResult("hi"), DateTimeOffset.UnixEpoch);
        available.IsAvailable.Should().BeTrue();
        available.TryGetValue(out var val).Should().BeTrue();
        val.Should().Be(new SampleResult("hi"));

        var availableNull = JobValue<string?>.Available(null);
        availableNull.Availability.Should().Be(JobValueAvailability.Available);
        availableNull.IsAvailable.Should().BeTrue();
        availableNull.TryGetValue(out _).Should().BeFalse();

        var missing = JobStepResult<SampleResult>.Missing(JobStatus.Succeeded);
        missing.IsAvailable.Should().BeFalse();
        missing.Status.Should().Be(JobStatus.Succeeded);
        missing.TryGetValue(out _).Should().BeFalse();

        var incompatible = JobStepResult<SampleResult>.Incompatible(JobStatus.Succeeded);
        incompatible.Availability.Should().Be(JobValueAvailability.Incompatible);
        incompatible.TryGetValue(out _).Should().BeFalse();

        var branch = new JobJoinBranchResult<SampleResult>
        {
            Id = Guid.NewGuid(),
            Function = "fn",
            Label = "b1",
            Status = JobStatus.Succeeded,
            Availability = JobValueAvailability.Available,
            Value = new SampleResult("branch"),
        };
        branch.IsAvailable.Should().BeTrue();
        branch.TryGetValue(out var branchVal).Should().BeTrue();
        branchVal.Should().Be(new SampleResult("branch"));
    }

    [Fact]
    public void named_label_and_output_key_stay_separate_and_reject_duplicate_output_keys()
    {
        var keyA = new JobStepKey<SampleResult>("step.a", "v1");
        var keyB = new JobStepKey<SampleResult>("step.b", "v1");

        // Named(key) defaults StepName to key.Name when label is unset; Named(label) overrides display label.
        var b1 = JobWorkflow.Start(new PayloadA("1"));
        b1.Root.Named(keyA).Then(new PayloadA("2")).Named("custom-label").Named(keyB);
        var wf1 = b1.Build();
        wf1.Root.StepName.Should().Be("step.a");
        wf1.Root.ResultName.Should().Be("step.a");
        wf1.Root.ResultVersion.Should().Be("v1");
        wf1.Root.OnSuccess!.StepName.Should().Be("custom-label");
        wf1.Root.OnSuccess.ResultName.Should().Be("step.b");
        wf1.Root.OnSuccess.ResultVersion.Should().Be("v1");

        // Duplicate output key across two scalar steps is rejected at Build().
        var dupScalar = JobWorkflow.Start(new PayloadA("1"));
        dupScalar.Root.Named(keyA).Then(new PayloadA("2")).Named(keyA);
        var actDupScalar = () => dupScalar.Build();
        actDupScalar.Should().Throw<InvalidOperationException>();

        // Duplicate output key between scalar step and typed fan-out is rejected at Build().
        var dupGroup = JobWorkflow.Start(new PayloadA("1"));
        dupGroup
            .Root.Named(keyA)
            .FanOut(keyA, branches =>
            {
                branches.Add(new PayloadA("b1"), b => b.Named("b1"));
            })
            .Join(new PayloadB(1), JoinPolicy.AllSucceeded);
        var actDupGroup = () => dupGroup.Build();
        actDupGroup.Should().Throw<InvalidOperationException>();

        // Branch labels inside typed fan-out never collide with the group key.
        var fanOut = JobWorkflow.Start(new PayloadA("1"));
        fanOut
            .Root.FanOut(keyB, branches =>
            {
                branches.Add(new PayloadA("b1"), b => b.Named("step.b"));
                branches.Add(new PayloadA("b2"), b => b.Named("other-label"));
            })
            .Join(new PayloadB(1), JoinPolicy.AllSucceeded);
        var builtFanOut = fanOut.Build();
        builtFanOut.Root.Branches[0].StepName.Should().Be("step.b");
        builtFanOut.Root.Branches[0].ResultName.Should().Be("step.b");
        builtFanOut.Root.Branches[1].StepName.Should().Be("other-label");
        builtFanOut.Root.Branches[1].ResultName.Should().Be("step.b");
    }

    [Fact]
    public void typed_job_context_copy_constructor_shares_attempt_buffer_and_fatal_verdict()
    {
        var key = new JobStepKey<SampleResult>("step.out", "v1");
        using var attemptState = new JobAttemptState(
            Guid.NewGuid(),
            JobType.TimeJob,
            workflowId: Guid.NewGuid(),
            claimGeneration: 1,
            resultName: key.Name,
            resultVersion: key.Version,
            maxValueBytes: 1024,
            (value, type) =>
                JobsValueSerialization.Serialize(value, type, JobsRequestSerializationOptions.Default, 1024)
        );

        var baseContext = new JobContext
        {
            FunctionName = "test.fn",
            WorkflowId = attemptState.WorkflowId,
            StepName = "step.out",
            ResultName = key.Name,
            ResultVersion = key.Version,
            AttemptState = attemptState,
        };

        var typedContext = new JobContext<PayloadA>(baseContext, new PayloadA("hello"));
        typedContext.SetResult(key, new SampleResult("from-typed"));

        attemptState.BufferedResult.Should().NotBeNull();
        attemptState.BufferedResult!.Name.Should().Be("step.out");

        // Second SetResult on base or typed context records InvalidStepOutput fatal verdict.
        var actDoubleSet = () => baseContext.SetResult(key, new SampleResult("again"));
        actDoubleSet.Should().Throw<InvalidOperationException>();
        attemptState.FatalVerdict.Should().NotBeNull();
        attemptState.FatalVerdict!.FailureFingerprint.Should().Be(JobFailureFingerprints.InvalidStepOutput);
    }

    [Fact]
    public async Task attempt_state_serializes_concurrent_writes_and_rejects_stale_captured_context()
    {
        using var attemptState = new JobAttemptState(
            Guid.NewGuid(),
            JobType.TimeJob,
            workflowId: null,
            claimGeneration: 1,
            resultName: null,
            resultVersion: null,
            maxValueBytes: 1024,
            (value, type) =>
                JobsValueSerialization.Serialize(value, type, JobsRequestSerializationOptions.Default, 1024)
        );

        var inFlight = 0;
        var maxConcurrent = 0;
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var write1 = attemptState.ExecuteSerializedWriteAsync(
            async ct =>
            {
                var current = Interlocked.Increment(ref inFlight);
                maxConcurrent = Math.Max(maxConcurrent, current);
                firstEntered.TrySetResult();
                await releaseFirst.Task.WaitAsync(ct);
                Interlocked.Decrement(ref inFlight);
                return true;
            },
            AbortToken
        );

        await firstEntered.Task.WaitAsync(AbortToken);

        var write2 = attemptState.ExecuteSerializedWriteAsync(
            _ =>
            {
                var current = Interlocked.Increment(ref inFlight);
                maxConcurrent = Math.Max(maxConcurrent, current);
                Interlocked.Decrement(ref inFlight);
                return Task.FromResult(true);
            },
            AbortToken
        );

        write2.IsCompleted.Should().BeFalse("concurrent attempt writes must serialize through the attempt gate");
        releaseFirst.TrySetResult();
        await Task.WhenAll(write1, write2);
        maxConcurrent.Should().Be(1);

        // Once invalidated, stale captured contexts are rejected immediately.
        await attemptState.InvalidateAsync();
        var actStale = () => attemptState.ExecuteSerializedWriteAsync(_ => Task.FromResult(true), AbortToken);
        await actStale.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public void serialization_enforces_uncompressed_byte_cap_with_and_without_gzip()
    {
        var plainOptions = new JobsRequestSerializationOptions { UseGZipCompression = false };
        var gzipOptions = new JobsRequestSerializationOptions { UseGZipCompression = true };
        var large = new SampleResult(new string('x', 200));

        var actPlain = () => JobsValueSerialization.Serialize(large, typeof(SampleResult), plainOptions, 64);
        actPlain.Should().Throw<InvalidOperationException>();

        // Even though 'x' * 200 compresses below 64 bytes, the uncompressed bound is checked BEFORE GZip.
        var actGzip = () => JobsValueSerialization.Serialize(large, typeof(SampleResult), gzipOptions, 64);
        actGzip.Should().Throw<InvalidOperationException>();

        var compressed = JobsValueSerialization.Serialize(large, typeof(SampleResult), gzipOptions, 512);
        var roundTrip = JobsValueSerialization.Deserialize<SampleResult>(compressed, gzipOptions, 512);
        roundTrip.Should().Be(large);

        var actBomb = () => JobsValueSerialization.Deserialize<SampleResult>(compressed, gzipOptions, 64);
        actBomb.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public async Task max_workflow_nodes_and_ordinary_metadata_guards_are_enforced()
    {
        using var host = new HostBuilder()
            .UseEnvironment(Headless.EnvironmentNames.Test)
            .ConfigureServices(services =>
            {
                services.AddHeadlessJobs(jobs =>
                {
                    jobs.AddModule<StepValuesTestModule>();
                    jobs.SetMaxJobValueBytes(1024);
                    jobs.ConfigureScheduler(s => s.MaxWorkflowNodes = 2);
                    jobs.DisableBackgroundServices();
                });
            })
            .Build();
        await host.StartAsync(AbortToken);

        try
        {
            var scheduler = host.Services.GetRequiredService<IJobScheduler>();
            var store = host.Services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();

            // 3 nodes exceeds MaxWorkflowNodes = 2.
            var tooBig = JobWorkflow.Start(new StepValuesArgs("c", "produce-one"));
            tooBig.Root.Then(new StepValuesArgs("c", "produce-one")).Then(new StepValuesArgs("c", "produce-one"));
            var actTooBig = () => scheduler.EnqueueAsync(tooBig.Build(), AbortToken);
            await actTooBig.Should().ThrowAsync<InvalidOperationException>();

            var fixedNow = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
            // Ordinary TimeJob writes must reject caller-supplied StepName / ResultName / ResultVersion.
            var badOrdinary = new TimeJobEntity
            {
                Id = Guid.NewGuid(),
                Function = StepValuesTestModule.StepFunction,
                StepName = "caller-injected",
                CreatedAt = fixedNow,
                UpdatedAt = fixedNow,
            };
            var actOrdinary = () => store.AddTimeJobsAsync([badOrdinary], AbortToken);
            await actOrdinary.Should().ThrowAsync<InvalidOperationException>();
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task keyed_supersede_clears_checkpoints_and_cross_tenant_reads_are_refused()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        using var host = new HostBuilder()
            .UseEnvironment(Headless.EnvironmentNames.Test)
            .ConfigureServices(services =>
            {
                services.AddSingleton<TimeProvider>(clock);
                services.AddHeadlessJobs(jobs =>
                {
                    jobs.AddModule<StepValuesTestModule>();
                    jobs.DisableBackgroundServices();
                });
            })
            .Build();
        await host.StartAsync(AbortToken);

        try
        {
            var store = host.Services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
            var key = new JobKey("invoice-1");

            var gen1Job = new TimeJobEntity
            {
                Function = StepValuesTestModule.StepFunction,
                ContractVersion = JobContract.InitialVersion,
                Request = Encoding.UTF8.GetBytes("{\"v\":1}"),
                ScheduledAt = clock.GetUtcNow(),
            };
            var created = await store.ScheduleKeyedTimeJobAsync(key, gen1Job, expectedGeneration: null, AbortToken);
            created.Disposition.Should().Be(JobScheduleDisposition.Created);

            var createdId = created.RunId!.Value;
            var claimed = await store.AcquireImmediateTimeJobsAsync([createdId], AbortToken);
            claimed.Should().ContainSingle();

            (
                await store.SaveJobCheckpointAsync(
                    JobValueOwnerKind.TimeJob,
                    createdId,
                    claimed[0].Lease.Generation,
                    "cp",
                    "v1",
                    Encoding.UTF8.GetBytes("1"),
                    maxKeysPerRow: 32,
                    AbortToken
                )
            )
                .Should()
                .BeTrue();

            var release = new JobExecutionState
            {
                JobId = createdId,
                FunctionName = StepValuesTestModule.StepFunction,
                Type = JobType.TimeJob,
                ClaimOwner = claimed[0].Lease.Holder,
                ClaimGeneration = claimed[0].Lease.Generation,
            };
            release.SetProperty(x => x.Status, JobStatus.Idle).SetProperty(x => x.ReleaseLock, value: true);
            (await store.UpdateTimeJobAsync(release, AbortToken)).Should().Be(1);

            var gen2Job = new TimeJobEntity
            {
                Function = StepValuesTestModule.StepFunction,
                ContractVersion = JobContract.InitialVersion,
                Request = Encoding.UTF8.GetBytes("{\"v\":2}"),
                ScheduledAt = clock.GetUtcNow().AddHours(2),
            };
            var replaced = await store.ScheduleKeyedTimeJobAsync(
                key,
                gen2Job,
                expectedGeneration: created.Generation,
                AbortToken
            );
            replaced.Disposition.Should().Be(JobScheduleDisposition.Replaced);

            (await store.GetJobCheckpointAsync(JobValueOwnerKind.TimeJob, createdId, "cp", AbortToken))
                .Should()
                .BeNull("superseding a keyed job must clear the old generation's checkpoints");

            // Cross-tenant step result read returns Unauthorized (Missing, null status).
            var wfId = Guid.NewGuid();
            var step1Id = wfId;
            var step2Id = Guid.NewGuid();
            var instance = new JobWorkflowInstanceEntity
            {
                Id = wfId,
                Name = "tenant-wf",
                RootFunction = StepValuesTestModule.StepFunction,
                Status = JobWorkflowStatus.Running,
                TenantId = "tenant-a",
                CreatedAt = clock.GetUtcNow(),
            };
            var root = new TimeJobEntity
            {
                Id = step1Id,
                WorkflowId = wfId,
                TenantId = "tenant-a",
                Function = StepValuesTestModule.StepFunction,
                StepName = "s1",
                ResultName = "s1",
                ResultVersion = "v1",
                CreatedAt = clock.GetUtcNow(),
                UpdatedAt = clock.GetUtcNow(),
            };
            var child = new TimeJobEntity
            {
                Id = step2Id,
                WorkflowId = wfId,
                ParentId = step1Id,
                TenantId = "tenant-a",
                Function = StepValuesTestModule.StepFunction,
                RunCondition = RunCondition.OnSuccess,
                CreatedAt = clock.GetUtcNow(),
                UpdatedAt = clock.GetUtcNow(),
            };
            root.Children.Add(child);
            var completion = new TimeJobEntity
            {
                Id = Guid.NewGuid(),
                WorkflowId = wfId,
                TenantId = "tenant-a",
                Function = JobContract.WorkflowCompletionFunction,
                CreatedAt = clock.GetUtcNow(),
                UpdatedAt = clock.GetUtcNow(),
            };
            await store.AddWorkflowAsync(
                instance,
                root,
                completion,
                [],
                deadlineDuration: null,
                seeder: null,
                AbortToken
            );

            var crossTenantRejected = await store.ReadWorkflowStepResultAsync(
                wfId,
                step2Id,
                callerTenantId: "tenant-b",
                rejectCrossTenant: true,
                "s1",
                AbortToken
            );
            crossTenantRejected.Authorized.Should().BeFalse();

            var crossTenantPermissive = await store.ReadWorkflowStepResultAsync(
                wfId,
                step2Id,
                callerTenantId: "tenant-b",
                rejectCrossTenant: false,
                "s1",
                AbortToken
            );
            crossTenantPermissive.Authorized.Should().BeTrue();

            var sameTenant = await store.ReadWorkflowStepResultAsync(
                wfId,
                step2Id,
                callerTenantId: "tenant-a",
                rejectCrossTenant: true,
                "s1",
                AbortToken
            );
            sameTenant.Authorized.Should().BeTrue();
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    private sealed class CyclicNode
    {
        public CyclicNode? Self { get; set; }
    }

    [Fact]
    public void unserializable_step_output_records_invalid_step_output_fatal_verdict()
    {
        var key = new JobStepKey<CyclicNode>("step.cyclic", "v1");
        using var attemptState = new JobAttemptState(
            Guid.NewGuid(),
            JobType.TimeJob,
            workflowId: Guid.NewGuid(),
            claimGeneration: 1,
            resultName: key.Name,
            resultVersion: key.Version,
            maxValueBytes: 1024,
            (value, type) =>
                JobsValueSerialization.Serialize(value, type, JobsRequestSerializationOptions.Default, 1024)
        );

        var cyclic = new CyclicNode();
        cyclic.Self = cyclic;

        var act = () => attemptState.SetResult(key, cyclic);
        act.Should().Throw<InvalidOperationException>();

        attemptState.FatalVerdict.Should().NotBeNull();
        attemptState.FatalVerdict!.FailureFingerprint.Should().Be(JobFailureFingerprints.InvalidStepOutput);
        attemptState.BufferedResult.Should().BeNull();

        // Non-finite IEEE floats throw ArgumentException from System.Text.Json and must also record InvalidStepOutput.
        var doubleKey = new JobStepKey<double>("step.nan", "v1");
        using var nanAttemptState = new JobAttemptState(
            Guid.NewGuid(),
            JobType.TimeJob,
            workflowId: Guid.NewGuid(),
            claimGeneration: 1,
            resultName: doubleKey.Name,
            resultVersion: doubleKey.Version,
            maxValueBytes: 1024,
            (value, type) =>
                JobsValueSerialization.Serialize(value, type, JobsRequestSerializationOptions.Default, 1024)
        );

        var actNan = () => nanAttemptState.SetResult(doubleKey, double.NaN);
        actNan.Should().Throw<InvalidOperationException>();
        nanAttemptState.FatalVerdict.Should().NotBeNull();
        nanAttemptState.FatalVerdict!.FailureFingerprint.Should().Be(JobFailureFingerprints.InvalidStepOutput);
        nanAttemptState.BufferedResult.Should().BeNull();
    }

    [Fact]
    public void captured_branches_builder_rejects_add_after_fanout_returns()
    {
        var key = new JobStepKey<SampleResult>("fanout.key", "v1");
        JobWorkflowBranchesBuilder? captured = null;

        var builder = JobWorkflow.Start(new PayloadA("root"));
        builder
            .Root.FanOut(key, branches =>
            {
                captured = branches;
                branches.Add(new PayloadA("b1"));
            })
            .Join(new PayloadB(1), JoinPolicy.AllSucceeded);

        var actLateAdd = () => captured!.Add(new PayloadA("late"));
        actLateAdd.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public async Task batch_update_rejection_preserves_earlier_root_and_its_checkpoints()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        using var host = new HostBuilder()
            .UseEnvironment(Headless.EnvironmentNames.Test)
            .ConfigureServices(services =>
            {
                services.AddSingleton<TimeProvider>(clock);
                services.AddHeadlessJobs(jobs =>
                {
                    jobs.AddModule<StepValuesTestModule>();
                    jobs.DisableBackgroundServices();
                });
            })
            .Build();
        await host.StartAsync(AbortToken);

        try
        {
            var store = host.Services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
            var now = clock.GetUtcNow();

            var root1Id = Guid.NewGuid();
            var root2Id = Guid.NewGuid();
            await store.AddTimeJobsAsync(
                [
                    new TimeJobEntity
                    {
                        Id = root1Id,
                        Function = StepValuesTestModule.StepFunction,
                        ContractVersion = JobContract.InitialVersion,
                        Request = Encoding.UTF8.GetBytes("{\"v\":1}"),
                        ScheduledAt = now,
                    },
                    new TimeJobEntity
                    {
                        Id = root2Id,
                        Function = StepValuesTestModule.StepFunction,
                        ContractVersion = JobContract.InitialVersion,
                        Request = Encoding.UTF8.GetBytes("{\"v\":1}"),
                        ScheduledAt = now,
                    },
                ],
                AbortToken
            );

            var claimed = await store.AcquireImmediateTimeJobsAsync([root1Id], AbortToken);
            (
                await store.SaveJobCheckpointAsync(
                    JobValueOwnerKind.TimeJob,
                    root1Id,
                    claimed[0].Lease.Generation,
                    "cp",
                    "v1",
                    Encoding.UTF8.GetBytes("1"),
                    maxKeysPerRow: 32,
                    AbortToken
                )
            )
                .Should()
                .BeTrue();

            var release = new JobExecutionState
            {
                JobId = root1Id,
                FunctionName = StepValuesTestModule.StepFunction,
                Type = JobType.TimeJob,
                ClaimOwner = claimed[0].Lease.Holder,
                ClaimGeneration = claimed[0].Lease.Generation,
            };
            release.SetProperty(x => x.Status, JobStatus.Idle).SetProperty(x => x.ReleaseLock, value: true);
            (await store.UpdateTimeJobAsync(release, AbortToken)).Should().Be(1);

            var edited1 = (await store.GetTimeJobByIdAsync(root1Id, AbortToken))!;
            edited1.Request = Encoding.UTF8.GetBytes("{\"v\":2}");
            var edited2 = (await store.GetTimeJobByIdAsync(root2Id, AbortToken))!;
            edited2.StepName = "caller-supplied-invalid";

            var actBatch = () => store.UpdateTimeJobsAsync([edited1, edited2], AbortToken);
            await actBatch.Should().ThrowAsync<InvalidOperationException>();

            // Root 1 must remain unchanged with its checkpoint intact.
            var after1 = (await store.GetTimeJobByIdAsync(root1Id, AbortToken))!;
            Encoding.UTF8.GetString(after1.Request!).Should().Be("{\"v\":1}");
            (await store.GetJobCheckpointAsync(JobValueOwnerKind.TimeJob, root1Id, "cp", AbortToken))
                .Should()
                .NotBeNull();

            // Also verify ChangesFanOutShape rejection on item 2 preserves item 1 and its checkpoint.
            var fanOutRootId = Guid.NewGuid();
            var fanOutJoinId = Guid.NewGuid();
            var fanOutBranchId = Guid.NewGuid();
            var fanOutRoot = new TimeJobEntity
            {
                Id = fanOutRootId,
                Function = StepValuesTestModule.StepFunction,
                ContractVersion = JobContract.InitialVersion,
                ScheduledAt = now.AddHours(1),
            };
            var fanOutBranch = new TimeJobEntity
            {
                Id = fanOutBranchId,
                Function = StepValuesTestModule.StepFunction,
                ContractVersion = JobContract.InitialVersion,
                RunCondition = RunCondition.OnSuccess,
                JoinId = fanOutJoinId,
                ScheduledAt = now.AddHours(2),
            };
            var fanOutJoin = new TimeJobEntity
            {
                Id = fanOutJoinId,
                Function = StepValuesTestModule.StepFunction,
                ContractVersion = JobContract.InitialVersion,
                RunCondition = RunCondition.OnSuccess,
                JoinPolicy = JoinPolicy.AllSucceeded,
                ScheduledAt = now.AddHours(3),
            };
            fanOutRoot.Children.Add(fanOutBranch);
            fanOutRoot.Children.Add(fanOutJoin);
            await store.AddTimeJobsAsync([fanOutRoot], AbortToken);

            var edited1Again = (await store.GetTimeJobByIdAsync(root1Id, AbortToken))!;
            edited1Again.Request = Encoding.UTF8.GetBytes("{\"v\":3}");
            var editedFanOut = (await store.GetTimeJobByIdAsync(fanOutRootId, AbortToken))!;
            editedFanOut.Children.Single(x => x.Id == fanOutBranchId).ScheduledAt = null;

            var actFanOutShape = () => store.UpdateTimeJobsAsync([edited1Again, editedFanOut], AbortToken);
            await actFanOutShape.Should().ThrowAsync<InvalidOperationException>();

            var afterShapeReject = (await store.GetTimeJobByIdAsync(root1Id, AbortToken))!;
            Encoding.UTF8.GetString(afterShapeReject.Request!).Should().Be("{\"v\":1}");
            (await store.GetJobCheckpointAsync(JobValueOwnerKind.TimeJob, root1Id, "cp", AbortToken))
                .Should()
                .NotBeNull("rejected fan-out shape edit in batch must preserve earlier root's checkpoints");
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task oversized_workflow_request_and_oversized_group_read_are_rejected()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        using var host = new HostBuilder()
            .UseEnvironment(Headless.EnvironmentNames.Test)
            .ConfigureServices(services =>
            {
                services.AddSingleton<TimeProvider>(clock);
                services.AddHeadlessJobs(jobs =>
                {
                    jobs.AddModule<StepValuesTestModule>();
                    jobs.UseGZipCompression(maxDecompressedBytes: 64);
                    jobs.DisableBackgroundServices();
                });
            })
            .Build();
        await host.StartAsync(AbortToken);

        try
        {
            var scheduler = host.Services.GetRequiredService<IJobScheduler>();
            var store = host.Services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();

            var oversized = JobWorkflow.Start(new StepValuesArgs(new string('a', 128), "produce-one"));
            var actOversized = () => scheduler.EnqueueAsync(oversized.Build(), AbortToken);
            await actOversized.Should().ThrowAsync<InvalidOperationException>();

            // Build a valid fan-out workflow and prove ReadWorkflowJoinBranchResultsAsync enforces maxTotalPayloadBytes.
            var wf = JobWorkflow.Start(new StepValuesArgs("c", "produce-one"));
            wf.Root.FanOut(JobsStepValuesScenarios.FanOutGroupKey, b =>
                {
                    b.Add(new StepValuesArgs("c", "b1"));
                    b.Add(new StepValuesArgs("c", "b2"));
                })
                .Join(new StepValuesArgs("c", "j"), JoinPolicy.AllSucceeded);

            var wfId = await scheduler.EnqueueAsync(wf.Build(), AbortToken);
            var root = (await store.GetTimeJobByIdAsync(wfId, AbortToken))!;
            var join = root.Children.Single(x => x.JoinPolicy is not null);
            var branches = root.Children.Where(x => x.JoinId == join.Id).ToArray();

            // Settle the root first and release its fan-out branches so they become due and claimable.
            var claimedRoot = await store.AcquireImmediateTimeJobsAsync([wfId], AbortToken);
            claimedRoot.Should().ContainSingle();
            var settleRoot = new JobExecutionState
            {
                JobId = wfId,
                WorkflowId = wfId,
                FunctionName = root.Function,
                Type = JobType.TimeJob,
                ClaimOwner = claimedRoot[0].Lease.Holder,
                ClaimGeneration = claimedRoot[0].Lease.Generation,
            };
            settleRoot
                .SetProperty(x => x.Status, JobStatus.Succeeded)
                .SetProperty(x => x.ExecutedAt, clock.GetUtcNow());
            (await store.UpdateTimeJobAsync(settleRoot, AbortToken)).Should().Be(1);
            await store.ApplyParentTerminalRunConditionsAsync(wfId, AbortToken);

            foreach (var branch in branches)
            {
                var claimed = await store.AcquireImmediateTimeJobsAsync([branch.Id], AbortToken);
                claimed.Should().ContainSingle();
                var settle = new JobExecutionState
                {
                    JobId = branch.Id,
                    WorkflowId = wfId,
                    FunctionName = branch.Function,
                    Type = JobType.TimeJob,
                    ClaimOwner = claimed[0].Lease.Holder,
                    ClaimGeneration = claimed[0].Lease.Generation,
                };
                settle
                    .SetProperty(x => x.Status, JobStatus.Succeeded)
                    .SetProperty(x => x.ExecutedAt, clock.GetUtcNow())
                    .SetProperty(
                        x => x.PendingStepResult,
                        new JobPendingStepResult
                        {
                            Name = JobsStepValuesScenarios.FanOutGroupKey.Name,
                            Version = JobsStepValuesScenarios.FanOutGroupKey.Version,
                            Payload = Encoding.UTF8.GetBytes("{\"branch\":\"long\",\"score\":123456}"),
                        }
                    );
                (await store.UpdateTimeJobAsync(settle, AbortToken)).Should().Be(1);
            }

            var actCapExceeded = () =>
                store.ReadWorkflowJoinBranchResultsAsync(
                    wfId,
                    join.Id,
                    callerTenantId: null,
                    rejectCrossTenant: false,
                    JobsStepValuesScenarios.FanOutGroupKey.Name,
                    maxTotalPayloadBytes: 32,
                    AbortToken
                );
            await actCapExceeded.Should().ThrowAsync<InvalidDataException>();
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task attempt_state_blocks_writes_after_fail_or_lease_loss()
    {
        var leaseLostSignaled = false;
        var key = new JobStepKey<SampleResult>("step.guard", "v1");
        using var attemptState = new JobAttemptState(
            Guid.NewGuid(),
            JobType.TimeJob,
            workflowId: Guid.NewGuid(),
            claimGeneration: 1,
            resultName: key.Name,
            resultVersion: key.Version,
            maxValueBytes: 1024,
            (value, type) =>
                JobsValueSerialization.Serialize(value, type, JobsRequestSerializationOptions.Default, 1024),
            onLeaseLost: () => leaseLostSignaled = true
        );

        // 1. After RecordIntentionalFailure, both SetResult and ExecuteSerializedWriteAsync are refused.
        var failEx = attemptState.RecordIntentionalFailure("stop now");
        failEx.Should().BeOfType<JobFailedException>();

        var actSetAfterFail = () => attemptState.SetResult(key, new SampleResult("too-late"));
        actSetAfterFail.Should().Throw<InvalidOperationException>();

        var actWriteAfterFail = () => attemptState.ExecuteSerializedWriteAsync(_ => Task.FromResult(true), AbortToken);
        await actWriteAfterFail.Should().ThrowAsync<InvalidOperationException>();

        // 2. When a checkpoint save loses its fence (returns false), AttemptState invalidates immediately.
        using var lostFenceState = new JobAttemptState(
            Guid.NewGuid(),
            JobType.TimeJob,
            workflowId: Guid.NewGuid(),
            claimGeneration: 1,
            resultName: key.Name,
            resultVersion: key.Version,
            maxValueBytes: 1024,
            (value, type) =>
                JobsValueSerialization.Serialize(value, type, JobsRequestSerializationOptions.Default, 1024),
            onLeaseLost: () => leaseLostSignaled = true
        );

        var actLostFence = () => lostFenceState.ExecuteSerializedWriteAsync(_ => Task.FromResult(false), AbortToken);
        await actLostFence.Should().ThrowAsync<OperationCanceledException>();
        leaseLostSignaled.Should().BeTrue();
        lostFenceState.IsInvalidated.Should().BeTrue();

        var actSetAfterLoss = () => lostFenceState.SetResult(key, new SampleResult("stale"));
        actSetAfterLoss.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void resolve_max_group_read_bytes_honors_configured_per_value_limit_above_default_cap()
    {
        var largeLimit = JobValueLimits.DefaultMaxGroupReadBytes + 1024;

        var resolved = JobValueLimits.ResolveMaxGroupReadBytes(maxFanOutWidth: 4, maxJobValueBytes: largeLimit);
        var defaultResolved = JobValueLimits.ResolveMaxGroupReadBytes(
            maxFanOutWidth: 512,
            maxJobValueBytes: JobValueLimits.DefaultMaxJobValueBytes
        );

        resolved.Should().Be(largeLimit);
        defaultResolved.Should().Be(JobValueLimits.DefaultMaxGroupReadBytes);
    }
}
