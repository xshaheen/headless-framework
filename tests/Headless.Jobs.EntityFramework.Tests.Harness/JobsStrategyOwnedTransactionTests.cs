// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Tests;

/// <summary>
/// Holds <see cref="StrategyOwnedTransactions" /> to the provider's real retrying strategy: each case runs under both
/// and must end the same way, so the suites that run under the first stand in for the second.
/// </summary>
public abstract class JobsStrategyOwnedTransactionTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, IJobsApplicationConfigurationFixture
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public virtual async Task an_operation_in_a_transaction_begun_outside_the_strategy_is_refused(bool retrying)
    {
        await using var context = _CreateContext(retrying);
        await using var transaction = await context.Database.BeginTransactionAsync(AbortToken);

        var query = async () => await _QueryAsync(context, AbortToken);

        await query.Should().ThrowAsync<InvalidOperationException>().WithMessage("*strategy*");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public virtual async Task an_operation_in_a_transaction_begun_inside_the_strategy_runs(bool retrying)
    {
        await using var strategyContext = _CreateContext(retrying);

        // The transaction lives on a second context, as every store write's does.
        var result = await strategyContext
            .Database.CreateExecutionStrategy()
            .ExecuteAsync(
                async ct =>
                {
                    await using var context = _CreateContext(retrying);
                    await using var transaction = await context.Database.BeginTransactionAsync(ct);

                    return await _QueryAsync(context, ct);
                },
                AbortToken
            );

        result.Should().Equal(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public virtual async Task an_operation_nested_in_another_running_strategy_runs(bool retrying)
    {
        await using var context = _CreateContext(retrying);

        var result = await new RunOnceStrategy(context).ExecuteAsync(
            async ct =>
            {
                await using var transaction = await context.Database.BeginTransactionAsync(ct);

                return await _QueryAsync(context, ct);
            },
            AbortToken
        );

        result.Should().Equal(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public virtual async Task the_refusal_returns_once_the_strategy_has_finished(bool retrying)
    {
        await using var context = _CreateContext(retrying);
        await context.Database.CreateExecutionStrategy().ExecuteAsync(ct => _QueryAsync(context, ct), AbortToken);
        await using var transaction = await context.Database.BeginTransactionAsync(AbortToken);

        var query = async () => await _QueryAsync(context, AbortToken);

        await query.Should().ThrowAsync<InvalidOperationException>().WithMessage("*strategy*");
    }

    private static Task<List<int>> _QueryAsync(ProbeContext context, CancellationToken cancellationToken) =>
        context.Database.SqlQueryRaw<int>("SELECT 1 AS \"Value\"").ToListAsync(cancellationToken);

    private ProbeContext _CreateContext(bool retrying)
    {
        var options = new DbContextOptionsBuilder<ProbeContext>();

        if (retrying)
        {
            fixture.ConfigureRetryingStore(options);
        }
        else
        {
            fixture.ConfigureJobsStore(options);
        }

        return new ProbeContext(options.Options);
    }

    private sealed class ProbeContext(DbContextOptions<ProbeContext> options) : DbContext(options);

    private sealed class RunOnceStrategy(DbContext context)
        : ExecutionStrategy(context, maxRetryCount: 0, maxRetryDelay: TimeSpan.Zero)
    {
        protected override bool ShouldRetryOn(Exception exception) => false;
    }
}
