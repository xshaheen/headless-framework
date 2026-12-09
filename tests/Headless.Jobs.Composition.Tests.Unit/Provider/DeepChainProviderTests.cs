// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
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
/// The in-memory provider claims and hydrates a chain to the configured <c>MaxChainDepth</c> — beyond the
/// old fixed grandchild cap — carrying the full field set at every level, and adds a chain tree all-or-nothing.
/// Cross-provider parity is proved in the EF harness.
/// </summary>
public sealed class DeepChainProviderTests : TestBase
{
    private sealed class FakeTimeJob : TimeJobEntity<FakeTimeJob>;

    private sealed class FakeCronJob : CronJobEntity;

    private const string _NodeA = "node-a";
    private static readonly DateTime _Now = new(2026, 06, 17, 12, 00, 00, DateTimeKind.Utc);
    private static readonly TimeSpan _Lease = TimeSpan.FromMinutes(5);

    private static JobsInMemoryPersistenceProvider<FakeTimeJob, FakeCronJob> _Create(
        int maxChainDepth = SchedulerOptionsBuilder.DefaultMaxChainDepth
    )
    {
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(new FakeTimeProvider(new DateTimeOffset(_Now, TimeSpan.Zero)));
        services.AddHeadlessGuidGenerator();
        services.AddSingleton(
            new SchedulerOptionsBuilder
            {
                NodeId = _NodeA,
                LeaseDuration = _Lease,
                MaxChainDepth = maxChainDepth,
            }
        );
        return new JobsInMemoryPersistenceProvider<FakeTimeJob, FakeCronJob>(services.BuildServiceProvider());
    }

    private static async Task<TimeJobEntity> _ClaimEarliestSingleAsync(
        JobsInMemoryPersistenceProvider<FakeTimeJob, FakeCronJob> provider
    )
    {
        var roots = (await provider.GetEarliestTimeJobsAsync(AbortToken)).Jobs;
        return (await provider.QueueTimeJobsAsync(roots, AbortToken).ToListAsync(AbortToken))
            .Should()
            .ContainSingle()
            .Subject;
    }

    /// <summary>
    /// Builds a linear chain <paramref name="depth"/> nodes long. The root carries an execution time inside the
    /// main-scheduler window; every descendant is a non-timed <c>OnSuccess</c> child with a distinct
    /// <c>RetryCount</c>/<c>OnNodeDeath</c> so a projection that drops a level or a field is caught.
    /// </summary>
    private static FakeTimeJob[] _LinearChain(int depth)
    {
        var nodes = new FakeTimeJob[depth];
        for (var level = 0; level < depth; level++)
        {
            var isRoot = level == 0;
            nodes[level] = new FakeTimeJob
            {
                Id = Guid.NewGuid(),
                Function = $"fn-{level}",
                Status = JobStatus.Idle,
                RetryCount = level, // distinct per level — a level-dropping projection resets it
                OnNodeDeath = level % 2 == 0 ? NodeDeathPolicy.Retry : NodeDeathPolicy.MarkFailed,
                ExecutionTime = isRoot ? _Now.AddMilliseconds(500) : null,
                RunCondition = isRoot ? null : RunCondition.OnSuccess,
                ParentId = isRoot ? null : nodes[level - 1].Id,
            };
        }

        return nodes;
    }

    [Fact]
    public async Task queue_time_jobs_hydrates_and_leases_the_full_chain_depth()
    {
        var provider = _Create();
        var chain = _LinearChain(depth: 5);
        await provider.AddTimeJobsAsync(chain, AbortToken);

        TimeJobEntity? node = await _ClaimEarliestSingleAsync(provider);

        for (var level = 0; level < chain.Length; level++)
        {
            node.Should().NotBeNull($"level {level} must be hydrated");
            node!.Id.Should().Be(chain[level].Id);
            node.Function.Should().Be($"fn-{level}");
            node.RetryCount.Should().Be(level);
            node.OnNodeDeath.Should().Be(chain[level].OnNodeDeath);
            if (level > 0)
            {
                node.RunCondition.Should().Be(RunCondition.OnSuccess);
                node.ParentId.Should().Be(chain[level - 1].Id);
            }

            node = node.Children.SingleOrDefault();
        }

        foreach (var seeded in chain.Skip(1))
        {
            var stored = (await provider.GetTimeJobByIdAsync(seeded.Id, AbortToken))!;
            stored.Lease.Holder.Should().Be(_NodeA);
            stored.Lease.ExpiresAt.Should().Be(new DateTimeOffset(_Now.Add(_Lease)));
        }
    }

    [Fact]
    public async Task queue_timed_out_time_jobs_hydrates_the_full_chain_depth()
    {
        var provider = _Create();
        var chain = _LinearChain(depth: 5);
        chain[0].ExecutionTime = _Now.AddMinutes(-2);
        await provider.AddTimeJobsAsync(chain, AbortToken);

        var claimed = await provider.QueueTimedOutTimeJobsAsync(AbortToken).ToListAsync(AbortToken);

        var node = claimed.Should().ContainSingle().Subject;
        for (var level = 0; level < chain.Length; level++)
        {
            node.Should().NotBeNull($"level {level} must be hydrated by the timed-out path");
            node!.Id.Should().Be(chain[level].Id);
            node = node.Children.SingleOrDefault();
        }
    }

    [Fact]
    public async Task hydration_and_claim_stop_at_the_configured_max_chain_depth()
    {
        var provider = _Create(maxChainDepth: 2);
        var chain = _LinearChain(depth: 4);
        await provider.AddTimeJobsAsync(chain, AbortToken);

        var claimed = await _ClaimEarliestSingleAsync(provider);

        claimed.Id.Should().Be(chain[0].Id);
        var child = claimed.Children.Should().ContainSingle().Subject;
        child.Id.Should().Be(chain[1].Id);
        child.Children.Should().BeEmpty("depth 2 stops one level below the root");
        (await provider.GetTimeJobByIdAsync(chain[2].Id, AbortToken))!.Lease.State.Should().NotBe(RowLeaseState.Active);
    }

    [Fact]
    public async Task claim_stops_at_a_non_idle_intermediate_node_and_prunes_its_tail()
    {
        var provider = _Create();
        var chain = _LinearChain(depth: 4);
        chain[2].Status = JobStatus.Succeeded;
        await provider.AddTimeJobsAsync(chain, AbortToken);

        var claimed = await _ClaimEarliestSingleAsync(provider);

        var child = claimed.Children.Should().ContainSingle().Subject;
        child.Id.Should().Be(chain[1].Id);
        child.Children.Should().BeEmpty("the claim stopped at the terminalized node");
        (await provider.GetTimeJobByIdAsync(chain[3].Id, AbortToken))!.Lease.State.Should().NotBe(RowLeaseState.Active);
    }

    [Theory]
    [InlineData("duplicate-in-tree")]
    [InlineData("child-collides-with-existing")]
    [InlineData("later-root-collides-with-earlier-child")]
    [InlineData("later-root-collides-with-existing")]
    public async Task add_time_jobs_rejects_whole_batch_on_any_id_collision(string scenario)
    {
        var provider = _Create();
        FakeTimeJob? existing = null;
        if (scenario is "child-collides-with-existing" or "later-root-collides-with-existing")
        {
            existing = new FakeTimeJob { Id = Guid.NewGuid(), Function = "existing" };
            await provider.AddTimeJobsAsync([existing], AbortToken);
        }

        FakeTimeJob[] batch;
        Guid[] mustStayAbsent;
        switch (scenario)
        {
            case "duplicate-in-tree":
            {
                var root = new FakeTimeJob { Id = Guid.NewGuid(), Function = "root" };
                root.Children =
                [
                    new FakeTimeJob
                    {
                        Id = root.Id,
                        Function = "child",
                        RunCondition = RunCondition.OnSuccess,
                    },
                ];
                batch = [root];
                mustStayAbsent = [root.Id];
                break;
            }
            case "child-collides-with-existing":
            {
                var root = new FakeTimeJob
                {
                    Id = Guid.NewGuid(),
                    Function = "root",
                    Children =
                    [
                        new FakeTimeJob
                        {
                            Id = existing!.Id,
                            Function = "colliding",
                            RunCondition = RunCondition.OnSuccess,
                        },
                    ],
                };
                batch = [root];
                mustStayAbsent = [root.Id];
                break;
            }
            case "later-root-collides-with-earlier-child":
            {
                var firstRoot = new FakeTimeJob { Id = Guid.NewGuid(), Function = "first-root" };
                var firstChild = new FakeTimeJob
                {
                    Id = Guid.NewGuid(),
                    Function = "first-child",
                    RunCondition = RunCondition.OnSuccess,
                };
                firstRoot.Children = [firstChild];
                batch = [firstRoot, new FakeTimeJob { Id = firstChild.Id, Function = "second-root" }];
                mustStayAbsent = [firstRoot.Id, firstChild.Id];
                break;
            }
            case "later-root-collides-with-existing":
            {
                var validRoot = new FakeTimeJob { Id = Guid.NewGuid(), Function = "valid-root" };
                batch = [validRoot, new FakeTimeJob { Id = existing!.Id, Function = "colliding-root" }];
                mustStayAbsent = [validRoot.Id];
                break;
            }
            default:
                throw new InvalidOperationException(scenario);
        }

        (await provider.AddTimeJobsAsync(batch, AbortToken)).Should().Be(0);
        foreach (var id in mustStayAbsent)
        {
            (await provider.GetTimeJobByIdAsync(id, AbortToken)).Should().BeNull();
        }

        if (existing is not null)
        {
            (await provider.GetTimeJobByIdAsync(existing.Id, AbortToken))!.Function.Should().Be("existing");
        }
    }

    [Fact]
    public async Task add_time_jobs_leaves_no_publication_barrier_state_on_committed_rows()
    {
        var provider = _Create();
        var chain = _LinearChain(depth: 4);

        await provider.AddTimeJobsAsync(chain, AbortToken);

        foreach (var node in chain)
        {
            var stored = (await provider.GetTimeJobByIdAsync(node.Id, AbortToken))!;
            stored.Status.Should().Be(JobStatus.Idle);
            stored.Lease.State.Should().NotBe(RowLeaseState.Active);
        }
    }

    [Fact]
    public void sync_reconcile_candidate_converges_on_the_live_row_not_the_passed_value()
    {
        // Reflection drives the private seam directly because interleaved stale index sync is not reproducible via public API.
        var provider = _Create();
        var providerType = typeof(JobsInMemoryPersistenceProvider<FakeTimeJob, FakeCronJob>);

        var timeJobs =
            (ConcurrentDictionary<Guid, FakeTimeJob>)
                providerType
                    .GetField("_timeJobs", BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly)!
                    .GetValue(provider)!;

        var candidates =
            (ConcurrentDictionary<Guid, byte>)
                providerType
                    .GetField(
                        "_reconcileCandidates",
                        BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly
                    )!
                    .GetValue(provider)!;

        var sync = providerType.GetMethod(
            "_SyncReconcileCandidate",
            BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly,
            null,
            [typeof(FakeTimeJob)],
            null
        )!;

        var id = Guid.NewGuid();
        var parentId = Guid.NewGuid();

        FakeTimeJob Candidate(JobStatus status) =>
            new()
            {
                Id = id,
                Function = "child",
                Status = status,
                ParentId = parentId,
                RunCondition = RunCondition.OnSuccess,
                ExecutionTime = _Now,
            };

        // Live row is a candidate (Idle); a stale writer syncs a non-candidate (Succeeded) value. Convergence on live
        // means the id is ADDED, not dropped — the false-negative the fix prevents.
        timeJobs[id] = Candidate(JobStatus.Idle);
        sync.Invoke(provider, [Candidate(JobStatus.Succeeded)]);
        candidates.Should().ContainKey(id, "the live row is a candidate, so the index must include it");

        // Live row is now a non-candidate (Succeeded); a stale writer syncs a candidate value. Convergence on live
        // means the id is REMOVED, not re-added on a stale value.
        timeJobs[id] = Candidate(JobStatus.Succeeded);
        sync.Invoke(provider, [Candidate(JobStatus.Idle)]);
        candidates.Should().NotContainKey(id, "the live row is not a candidate, so the index must exclude it");
    }
}
