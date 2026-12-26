// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using Headless.Primitives;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// <c>RunAsync(db, state, …)</c>: a static block reaches its values through the state, and every attempt, join, and
/// rehearsal treats it as the block that captures them.
/// </summary>
public sealed class EfUnitOfWorkRunStateTests : TestBase
{
    [Fact]
    public async Task should_commit_and_return_the_result_of_a_static_block()
    {
        await using var host = await EfUnitOfWorkHost.CreateAsync();
        await using var session = host.CreateSession();

        await session.Factory.RunAsync(
            session.Db,
            (session.Db, Name: "first"),
            static (_, state, ct) =>
            {
                ct.Should().Be(AbortToken);

                return _InsertAsync(state.Db, state.Name, ct);
            },
            AbortToken
        );
        session.Db.ChangeTracker.Clear();
        var counter = await session.Factory.RunAsync(
            session.Db,
            (session.Db, Counter: 7),
            static async (_, state, ct) =>
            {
                ct.Should().Be(AbortToken);
                var row = new ProbeRow { Name = "second", Counter = state.Counter };
                state.Db.Probes.Add(row);
                await state.Db.SaveChangesAsync(ct);

                return row.Counter;
            },
            AbortToken
        );

        counter.Should().Be(7);
        (await host.CountProbeRowsAsync()).Should().Be(2);
    }

    [Fact]
    public async Task should_roll_back_and_empty_the_tracker_when_a_static_block_throws()
    {
        await using var host = await EfUnitOfWorkHost.CreateAsync();
        await using var session = host.CreateSession();

        var act = () =>
            session.Factory.RunAsync(
                session.Db,
                session.Db,
                static async (_, db, ct) =>
                {
                    await _InsertAsync(db, "doomed", ct);

                    throw new InvalidOperationException("state block failed");
                },
                AbortToken
            );

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("state block failed");
        session.Db.ChangeTracker.Entries().Should().BeEmpty();
        (await host.CountProbeRowsAsync()).Should().Be(0);
    }

    [Fact]
    public async Task should_roll_back_and_return_the_error_of_a_static_block()
    {
        await using var host = await EfUnitOfWorkHost.CreateAsync();
        await using var session = host.CreateSession();

        var result = await session.Factory.RunAsync(
            session.Db,
            session.Db,
            static async (_, db, ct) =>
            {
                await _InsertAsync(db, "refused", ct);

                return Result.Failure(Error.Conflict("probe:refused", "Refused"));
            },
            AbortToken
        );

        result.IsSuccess.Should().BeFalse();
        (await host.CountProbeRowsAsync()).Should().Be(0);
    }

    [Fact]
    public async Task should_join_the_owners_unit_and_leave_the_commit_to_it()
    {
        await using var host = await EfUnitOfWorkHost.CreateAsync();
        await using var session = host.CreateSession();

        await session.Factory.RunAsync(
            session.Db,
            session,
            static async (owner, session, ct) =>
            {
                var joined = await session.Factory.RunAsync(
                    session.Db,
                    session.Db,
                    static async (unit, db, joinedCt) =>
                    {
                        await _InsertAsync(db, "joined", joinedCt);

                        return unit;
                    },
                    ct
                );

                joined.Should().BeSameAs(owner);
                owner.State.Should().Be(UnitOfWorkState.Active);
            },
            AbortToken
        );

        (await host.CountProbeRowsAsync()).Should().Be(1);
    }

    [Fact]
    public async Task should_hand_every_attempt_the_same_state_when_the_block_replays()
    {
        await using var host = await EfUnitOfWorkHost.CreateAsync(configureOptions: static options =>
            options.ReplaceService<IExecutionStrategyFactory, RetryExecutionStrategyFactory>()
        );
        await using var session = host.CreateSession();
        var attempts = new List<IUnitOfWork>();

        await session.Factory.RunAsync(
            session.Db,
            (session.Db, Attempts: attempts),
            static async (unit, state, ct) =>
            {
                state.Db.ChangeTracker.Entries().Should().BeEmpty("each attempt begins on an empty tracker");
                state.Attempts.Add(unit);
                await _InsertAsync(state.Db, "row", ct);

                if (state.Attempts.Count == 1)
                {
                    throw new TransientMarkerException();
                }
            },
            AbortToken
        );

        attempts.Should().HaveCount(2).And.OnlyHaveUniqueItems("each attempt runs on a unit of its own");
        (await host.CountProbeRowsAsync()).Should().Be(1);
    }

    [Fact]
    public async Task should_rehearse_a_static_block_and_commit_only_the_second_pass()
    {
        await using var host = await EfUnitOfWorkHost.CreateAsync(static services => services.AddRehearsal());
        await using var session = host.CreateSession();
        var outcomes = new List<UnitOfWorkFailureReason?>();

        await session.Factory.RunAsync(
            session.Db,
            (session.Db, Outcomes: outcomes),
            static async (unit, state, ct) =>
            {
                unit.OnFailed(failure =>
                {
                    state.Outcomes.Add(failure.Reason);

                    return ValueTask.CompletedTask;
                });
                unit.OnCompleted(() =>
                {
                    state.Outcomes.Add(null);

                    return ValueTask.CompletedTask;
                });
                await _InsertAsync(state.Db, "row", ct);
            },
            AbortToken
        );

        outcomes.Should().Equal(UnitOfWorkFailureReason.Rehearsed, null);
        (await host.CountProbeRowsAsync()).Should().Be(1);
    }

    private static async Task _InsertAsync(ProbeDbContext db, string name, CancellationToken cancellationToken)
    {
        db.Probes.Add(new ProbeRow { Name = name });
        await db.SaveChangesAsync(cancellationToken);
    }
}
