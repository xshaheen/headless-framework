// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.Primitives;
using Headless.UnitOfWork;

namespace Tests.Transactions;

public sealed partial class JobsManagerCoordinatedRoutingTests
{
    [Fact]
    public async Task enlisted_chain_facade_refuses_a_unit_without_a_relational_resource_before_manager_effects()
    {
        var middlewareCalls = 0;
        using var dispatch = _ReplaceScheduleDispatch(
            (_, next, ct) =>
            {
                middlewareCalls++;
                return next(ct);
            }
        );
        var sut = _CreateSut(CoordinatorMode.NonRelational, withWriter: true);
        var (facade, chain) = _ChainFacade(sut);

        var enqueue = () => facade.EnqueueAsync(chain, AbortToken);
        await enqueue.Should().ThrowAsync<InvalidOperationException>().WithMessage(_NoRelationalResourceRefusal);

        middlewareCalls.Should().Be(0);
        await sut
            .Persistence.DidNotReceive()
            .AddTimeJobsAsync(Arg.Any<TimeJobEntity[]>(), Arg.Any<CancellationToken>());
        await sut
            .Writer.DidNotReceive()
            .WriteTimeJobsAsync(
                Arg.Any<TimeJobEntity[]>(),
                Arg.Any<TimeJobDueTimeSeeder?>(),
                Arg.Any<IRelationalUnitOfWorkResource>(),
                Arg.Any<CancellationToken>()
            );
        sut.Scheduler.DidNotReceiveWithAnyArgs().RestartIfNeeded(default);
        await sut.Notification.DidNotReceiveWithAnyArgs().AddTimeJobNotifyAsync(default);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task chain_facade_hands_the_whole_tree_to_one_write_chosen_by_the_receiver(bool coordinated)
    {
        var middlewareCalls = 0;
        using var dispatch = _ReplaceScheduleDispatch(
            (_, next, ct) =>
            {
                middlewareCalls++;
                return next(ct);
            }
        );
        var sut = _CreateSut(coordinated ? CoordinatorMode.LiveRelational : CoordinatorMode.None, withWriter: true);
        var (facade, chain) = _ChainFacade(sut);

        var id = await facade.EnqueueAsync(chain, AbortToken);

        id.Should().NotBeEmpty();
        middlewareCalls.Should().BePositive();

        if (coordinated)
        {
            await sut
                .Writer.Received(1)
                .WriteWorkflowAsync(
                    Arg.Is<JobWorkflowInstanceEntity>(instance => instance.Id == id),
                    Arg.Is<TimeJobEntity>(root => _IsWholeChain(root)),
                    Arg.Is<TimeJobEntity>(completion =>
                        completion.WorkflowId == id && JobContract.IsWorkflowCompletionFunction(completion.Function)
                    ),
                    Arg.Any<IReadOnlyList<JobCompensationDescriptorEntity>>(),
                    Arg.Any<TimeSpan?>(),
                    Arg.Any<TimeJobDueTimeSeeder?>(),
                    Arg.Any<IRelationalUnitOfWorkResource>(),
                    Arg.Any<CancellationToken>()
                );
            await sut
                .Persistence.DidNotReceive()
                .AddWorkflowAsync(
                    Arg.Any<JobWorkflowInstanceEntity>(),
                    Arg.Any<TimeJobEntity>(),
                    Arg.Any<TimeJobEntity>(),
                    Arg.Any<IReadOnlyList<JobCompensationDescriptorEntity>>(),
                    Arg.Any<TimeSpan?>(),
                    Arg.Any<TimeJobDueTimeSeeder?>(),
                    Arg.Any<CancellationToken>()
                );
        }
        else
        {
            await sut
                .Persistence.Received(1)
                .AddWorkflowAsync(
                    Arg.Is<JobWorkflowInstanceEntity>(instance => instance.Id == id),
                    Arg.Is<TimeJobEntity>(root => _IsWholeChain(root)),
                    Arg.Is<TimeJobEntity>(completion =>
                        completion.WorkflowId == id && JobContract.IsWorkflowCompletionFunction(completion.Function)
                    ),
                    Arg.Any<IReadOnlyList<JobCompensationDescriptorEntity>>(),
                    Arg.Any<TimeSpan?>(),
                    Arg.Any<TimeJobDueTimeSeeder?>(),
                    Arg.Any<CancellationToken>()
                );
            await sut
                .Writer.DidNotReceive()
                .WriteWorkflowAsync(
                    Arg.Any<JobWorkflowInstanceEntity>(),
                    Arg.Any<TimeJobEntity>(),
                    Arg.Any<TimeJobEntity>(),
                    Arg.Any<IReadOnlyList<JobCompensationDescriptorEntity>>(),
                    Arg.Any<TimeSpan?>(),
                    Arg.Any<TimeJobDueTimeSeeder?>(),
                    Arg.Any<IRelationalUnitOfWorkResource>(),
                    Arg.Any<CancellationToken>()
                );
        }
    }

    // One root carrying both conditional children: the instance, tree, and completion row reach storage in a single
    // call, so their atomicity is that call's (the unit's transaction when enlisted, the provider's when autonomous).
    private static bool _IsWholeChain(TimeJobEntity root) =>
        root.Children.Count == 2 && root.Children.All(child => child.ParentId == root.Id);

    private static (IJobScheduler Facade, JobWorkflow Chain) _ChainFacade(Sut sut)
    {
        var registry = _BuildRegistry();
        var builder = JobWorkflow.Start<RoutingJob>(_NodeNow.AddHours(1));
        builder.Root.Then<RoutingJob>();
        builder.Root.Catch<RoutingJob>();
        var facade = new JobScheduler(
            sut.Time,
            sut.Cron,
            registry,
            Substitute.For<IInternalJobManager>(),
            sut.Scheduler,
            new JobsRequestSerializationOptions(),
            JobSchedulingPolicies.Empty
        );
        return (facade, builder.Build());
    }

    private sealed class RoutingJob : Headless.Jobs.IJob
    {
        public ValueTask<Result> ExecuteAsync(Headless.Jobs.JobContext context, CancellationToken cancellationToken) =>
            ValueTask.FromResult(Result.Success);
    }
}
