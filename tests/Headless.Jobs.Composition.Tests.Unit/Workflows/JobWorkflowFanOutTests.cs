// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.Primitives;

namespace Tests.Chains;

/// <summary>
/// Pins the fan-out authoring contract: a fan-out takes the place of <c>Then</c>, holds at least one single-step
/// branch, and must be joined before <see cref="JobWorkflowBuilder.Build"/>; the join continues the chain.
/// </summary>
public sealed class JobWorkflowFanOutTests
{
    [Fact]
    public void a_fan_out_freezes_its_branches_and_its_join_as_the_success_child()
    {
        var builder = JobWorkflow.Start(new OrderRequest(1));
        builder
            .Root.FanOut(branches => branches.Add(new ChargeRequest(2)).Add<CleanupJob>())
            .Join(new ReceiptRequest(3), JoinPolicy.AllCompleted);

        var chain = builder.Build();

        chain.Root.Branches.Should().HaveCount(2);
        chain.Root.Branches[0].PayloadType.Should().Be<ChargeRequest>();
        chain.Root.Branches[1].JobType.Should().Be<CleanupJob>();
        chain.Root.OnSuccess!.PayloadType.Should().Be<ReceiptRequest>();
        chain.Root.OnSuccess.JoinPolicy.Should().Be(JoinPolicy.AllCompleted);
        chain.Root.JoinPolicy.Should().BeNull();
        chain.Root.Branches.Should().OnlyContain(branch => branch.JoinPolicy == null && branch.Branches.Count == 0);
    }

    [Fact]
    public void the_join_policy_defaults_to_all_succeeded()
    {
        var builder = JobWorkflow.Start(new OrderRequest(1));
        builder.Root.FanOut(branches => branches.Add(new ChargeRequest(2))).Join<CleanupJob>();

        builder.Build().Root.OnSuccess!.JoinPolicy.Should().Be(JoinPolicy.AllSucceeded);
    }

    [Fact]
    public void the_join_handle_continues_the_chain_with_then_and_catch()
    {
        var builder = JobWorkflow.Start(new OrderRequest(1));
        var join = builder.Root.FanOut(branches => branches.Add(new ChargeRequest(2))).Join(new ReceiptRequest(3));
        join.Then(new NotifyRequest(4));
        join.Catch(new RefundRequest(5));

        var chain = builder.Build();

        chain.Root.OnSuccess!.OnSuccess!.PayloadType.Should().Be<NotifyRequest>();
        chain.Root.OnSuccess.OnFailure!.PayloadType.Should().Be<RefundRequest>();
        chain.Depth.Should().Be(3);
    }

    [Fact]
    public void a_fan_out_node_may_still_catch_its_own_failure()
    {
        var builder = JobWorkflow.Start(new OrderRequest(1));
        builder.Root.FanOut(branches => branches.Add(new ChargeRequest(2))).Join(new ReceiptRequest(3));
        builder.Root.Catch(new RefundRequest(4));

        builder.Build().Root.OnFailure!.PayloadType.Should().Be<RefundRequest>();
    }

    [Fact]
    public void branches_count_one_level_toward_depth()
    {
        var builder = JobWorkflow.Start(new OrderRequest(1));
        builder.Root.FanOut(branches => branches.Add(new ChargeRequest(2))).Join(new ReceiptRequest(3));

        builder.Build().Depth.Should().Be(2);
    }

    [Fact]
    public void a_fan_out_without_a_branch_is_rejected()
    {
        var builder = JobWorkflow.Start(new OrderRequest(1));

        var act = () => builder.Root.FanOut(_ => { });

        act.Should().Throw<InvalidOperationException>().WithMessage("*at least one branch*");
    }

    [Fact]
    public void a_fan_out_after_then_is_rejected()
    {
        var builder = JobWorkflow.Start(new OrderRequest(1));
        builder.Root.Then(new ChargeRequest(2));

        var act = () => builder.Root.FanOut(branches => branches.Add(new ChargeRequest(3)));

        act.Should().Throw<InvalidOperationException>().WithMessage("*success edge*");
    }

    [Fact]
    public void then_after_a_fan_out_is_rejected()
    {
        var builder = JobWorkflow.Start(new OrderRequest(1));
        builder.Root.FanOut(branches => branches.Add(new ChargeRequest(2))).Join(new ReceiptRequest(3));

        var act = () => builder.Root.Then(new NotifyRequest(4));

        act.Should().Throw<InvalidOperationException>().WithMessage("*fans out*");
    }

    [Fact]
    public void a_second_join_is_rejected()
    {
        var builder = JobWorkflow.Start(new OrderRequest(1));
        var fanOut = builder.Root.FanOut(branches => branches.Add(new ChargeRequest(2)));
        fanOut.Join(new ReceiptRequest(3));

        var act = () => fanOut.Join(new NotifyRequest(4));

        act.Should().Throw<InvalidOperationException>().WithMessage("*already has a join*");
    }

    [Fact]
    public void an_undefined_join_policy_is_rejected()
    {
        var builder = JobWorkflow.Start(new OrderRequest(1));
        var fanOut = builder.Root.FanOut(branches => branches.Add(new ChargeRequest(2)));

        var act = () => fanOut.Join(new ReceiptRequest(3), (JoinPolicy)42);

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void build_rejects_a_fan_out_that_was_never_joined()
    {
        var builder = JobWorkflow.Start(new OrderRequest(1));
        builder.Root.FanOut(branches => branches.Add(new ChargeRequest(2)));

        var act = builder.Build;

        act.Should().Throw<InvalidOperationException>().WithMessage("*no join*");
    }

    [Fact]
    public void a_fan_out_is_rejected_after_build()
    {
        var builder = JobWorkflow.Start(new OrderRequest(1));
        builder.Build();

        var act = () => builder.Root.FanOut(branches => branches.Add(new ChargeRequest(2)));

        act.Should().Throw<InvalidOperationException>().WithMessage("*already been built*");
    }

    private sealed record OrderRequest(int Id);

    private sealed record ChargeRequest(int Id);

    private sealed record RefundRequest(int Id);

    private sealed record ReceiptRequest(int Id);

    private sealed record NotifyRequest(int Id);

    private sealed class CleanupJob : Headless.Jobs.IJob
    {
        public ValueTask<Result> ExecuteAsync(Headless.Jobs.JobContext context, CancellationToken cancellationToken) =>
            ValueTask.FromResult(Result.Success);
    }
}
