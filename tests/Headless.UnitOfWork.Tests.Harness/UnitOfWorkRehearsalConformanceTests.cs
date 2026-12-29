// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Tests;

/// <summary>One owned <c>RunAsync</c> spelling, run through the factory of a rehearsing host.</summary>
public delegate Task<Result<int>> RehearsedRun(
    IUnitOfWorkFactory factory,
    Func<IUnitOfWorkRunContext, CancellationToken, Task<Result<int>>> operation,
    CancellationToken cancellationToken
);

/// <summary>
/// What a Development or Test host does with an owned block, on a real database: it runs the block, rolls it back, and
/// runs it again to commit. The first pass leaves no row and no lock, each callback reports the pass it belongs to, a
/// block that cannot run twice fails with a log that says why, and a block that must not run twice runs once.
/// </summary>
public abstract class UnitOfWorkRehearsalConformanceTests(IUnitOfWorkRunFixture probes, RehearsedRun run) : TestBase
{
    private static readonly Error _Refused = new ConflictError("test:refused", "The block refused.");

    [Fact]
    public virtual async Task should_roll_back_the_first_pass_and_commit_the_second_when_the_host_rehearses()
    {
        await probes.ResetAsync(AbortToken);
        await using var host = RehearsalHost.Create();
        var units = new List<IUnitOfWork>();
        var completedOn = new List<int>();
        var failures = new List<(int Pass, UnitOfWorkFailureReason Reason, int Rows)>();
        var rowsAtStart = new List<int>();

        var result = await run(
            host.Factory,
            async (context, ct) =>
            {
                units.Add(context.UnitOfWork);
                var pass = units.Count;
                rowsAtStart.Add(await probes.CountProbeRowsAsync(ct));
                context.UnitOfWork.OnCompleted(() =>
                {
                    completedOn.Add(pass);

                    return ValueTask.CompletedTask;
                });
                context.UnitOfWork.OnFailed(async failure =>
                    // A second connection reads the table, so a lock the rolled-back pass still held would block here.
                    failures.Add((pass, failure.Reason, await probes.CountProbeRowsAsync(AbortToken)))
                );
                await context.InsertProbeRowAsync($"pass-{pass}", ct);

                return pass;
            },
            AbortToken
        );

        result.Should().Be((Result<int>)2, "the caller gets the result of the pass that committed");
        units.Should().HaveCount(2);
        units[1].Should().NotBeSameAs(units[0]);
        units[0].Failure!.Reason.Should().Be(UnitOfWorkFailureReason.Rehearsed);
        units[1].State.Should().Be(UnitOfWorkState.Completed);
        rowsAtStart.Should().Equal(0, 0);
        completedOn.Should().Equal(2);
        failures.Should().Equal((1, UnitOfWorkFailureReason.Rehearsed, 0));
        (await probes.CountProbeRowsAsync(AbortToken)).Should().Be(1);
        host.Logs.Should().NotContain(entry => entry.Level >= LogLevel.Warning);
    }

    [Fact]
    public virtual async Task should_throw_the_blocks_exception_and_name_the_rehearsal_when_only_the_second_pass_throws()
    {
        await probes.ResetAsync(AbortToken);
        await using var host = RehearsalHost.Create();
        var passes = 0;
        var failures = new List<UnitOfWorkFailureReason>();

        var act = () =>
            run(
                host.Factory,
                async (context, ct) =>
                {
                    context.UnitOfWork.OnFailed(failure =>
                    {
                        failures.Add(failure.Reason);

                        return ValueTask.CompletedTask;
                    });
                    await context.InsertProbeRowAsync("row", ct);

                    return ++passes == 1 ? passes : throw new ProbeFaultException();
                },
                AbortToken
            );

        await act.Should().ThrowAsync<ProbeFaultException>();
        passes.Should().Be(2);
        failures.Should().Equal(UnitOfWorkFailureReason.Rehearsed, UnitOfWorkFailureReason.RolledBack);
        (await probes.CountProbeRowsAsync(AbortToken)).Should().Be(0);
        _AssertNamesTheRehearsal(host);
    }

    [Fact]
    public virtual async Task should_return_the_error_and_name_the_rehearsal_when_only_the_second_pass_refuses()
    {
        await probes.ResetAsync(AbortToken);
        await using var host = RehearsalHost.Create();
        var passes = 0;

        var result = await run(
            host.Factory,
            async (context, ct) =>
            {
                await context.InsertProbeRowAsync("row", ct);

                return ++passes == 1 ? passes : _Refused;
            },
            AbortToken
        );

        result.TryGetError(out var error).Should().BeTrue();
        error.Should().BeSameAs(_Refused);
        (await probes.CountProbeRowsAsync(AbortToken)).Should().Be(0);
        _AssertNamesTheRehearsal(host).Message.Should().Contain("test:refused");
    }

    [Fact]
    public virtual async Task should_run_once_and_commit_when_the_block_prevented_its_retry()
    {
        await probes.ResetAsync(AbortToken);
        await using var host = RehearsalHost.Create();
        var passes = 0;

        _ = await run(
            host.Factory,
            async (context, ct) =>
            {
                context.UnitOfWork.PreventRetry("calls a payment provider");
                await context.InsertProbeRowAsync("row", ct);

                return ++passes;
            },
            AbortToken
        );

        passes.Should().Be(1);
        (await probes.CountProbeRowsAsync(AbortToken)).Should().Be(1);
        host.Logs.Should()
            .ContainSingle(entry => entry.EventId.Id == RehearsalHost.NotRehearsedEventId)
            .Which.Message.Should()
            .Contain("calls a payment provider");
    }

    [Theory]
    [InlineData(FirstPassEnding.Throws)]
    [InlineData(FirstPassEnding.ReturnsAnError)]
    [InlineData(FirstPassEnding.RollsBack)]
    public virtual async Task should_run_once_when_the_first_pass_did_not_succeed(FirstPassEnding ending)
    {
        await probes.ResetAsync(AbortToken);
        await using var host = RehearsalHost.Create();
        var passes = 0;
        var failures = new List<UnitOfWorkFailureReason>();

        var act = () =>
            run(
                host.Factory,
                async (context, ct) =>
                {
                    passes++;
                    context.UnitOfWork.OnFailed(failure =>
                    {
                        failures.Add(failure.Reason);

                        return ValueTask.CompletedTask;
                    });
                    await context.InsertProbeRowAsync("row", ct);

                    switch (ending)
                    {
                        case FirstPassEnding.Throws:
                            throw new ProbeFaultException();
                        case FirstPassEnding.ReturnsAnError:
                            return _Refused;
                        default:
                            await context.UnitOfWork.RollbackAsync();
                            return passes;
                    }
                },
                AbortToken
            );

        if (ending is FirstPassEnding.Throws)
        {
            await act.Should().ThrowAsync<ProbeFaultException>();
        }
        else
        {
            (await act()).IsSuccess.Should().Be(ending is FirstPassEnding.RollsBack);
        }

        passes.Should().Be(1);
        failures.Should().Equal(UnitOfWorkFailureReason.RolledBack);
        (await probes.CountProbeRowsAsync(AbortToken)).Should().Be(0);
        host.Logs.Should().NotContain(entry => entry.EventId.Id == RehearsalHost.RepeatFailedEventId);
    }

    [Fact]
    public virtual async Task should_run_once_when_the_environment_is_production_whatever_the_option_says()
    {
        await probes.ResetAsync(AbortToken);
        await using var host = RehearsalHost.Create(Environments.Production);
        var passes = 0;

        _ = await run(
            host.Factory,
            async (context, ct) =>
            {
                await context.InsertProbeRowAsync("row", ct);

                return ++passes;
            },
            AbortToken
        );

        passes.Should().Be(1);
        (await probes.CountProbeRowsAsync(AbortToken)).Should().Be(1);
    }

    private static CategoryLogEntry _AssertNamesTheRehearsal(RehearsalHost host)
    {
        var entry = host
            .Logs.Should()
            .ContainSingle(entry => entry.EventId.Id == RehearsalHost.RepeatFailedEventId)
            .Subject;
        entry.Level.Should().Be(LogLevel.Error);
        entry.Message.Should().Contain("rehearsal").And.Contain("Production").And.Contain("first retry");
        entry.Message.Should().Contain("UnitOfWorkRehearsalOptions.Enabled").And.Contain("PreventRetry");

        return entry;
    }

    public enum FirstPassEnding
    {
        Throws,
        ReturnsAnError,
        RollsBack,
    }

    private sealed class ProbeFaultException() : InvalidOperationException("The block cannot run a second time.");
}

/// <summary>The spellings every database shares: the attempt's own connection is raw ADO.NET, or a context's.</summary>
public static class RehearsedRuns
{
    /// <summary>A block on the connection its attempt opened; <paramref name="run" /> is the provider's overload.</summary>
    public static RehearsedRun Raw(
        Func<
            IUnitOfWorkFactory,
            Func<IUnitOfWork, CancellationToken, Task<Result<int>>>,
            CancellationToken,
            Task<Result<int>>
        > run
    )
    {
        return (factory, operation, cancellationToken) =>
            run(factory, (unit, ct) => operation(new RawContext(unit), ct), cancellationToken);
    }

    /// <summary><c>RunAsync(db, …)</c> on a fresh context, which writes its rows through the change tracker.</summary>
    public static RehearsedRun EntityFramework(Action<DbContextOptionsBuilder> useProvider)
    {
        return async (factory, operation, cancellationToken) =>
        {
            var builder = new DbContextOptionsBuilder<ReplayProbeDbContext>();
            useProvider(builder);
            await using var db = new ReplayProbeDbContext(builder.Options);

            return await factory.RunAsync(
                db,
                (unit, ct) =>
                {
                    db.ChangeTracker.Entries().Should().BeEmpty("each pass starts on an empty change tracker");

                    return operation(new ContextOver(db, unit), ct);
                },
                cancellationToken
            );
        };
    }

    private sealed class RawContext(IUnitOfWork unitOfWork) : IUnitOfWorkRunContext
    {
        public IUnitOfWork UnitOfWork => unitOfWork;

        public Task InsertProbeRowAsync(string name, CancellationToken cancellationToken)
        {
            return RelationalUnitOfWorkFixtureSupport.InsertProbeRowAsync(unitOfWork, name, cancellationToken);
        }
    }

    private sealed class ContextOver(ReplayProbeDbContext db, IUnitOfWork unitOfWork) : IUnitOfWorkRunContext
    {
        public IUnitOfWork UnitOfWork => unitOfWork;

        public async Task InsertProbeRowAsync(string name, CancellationToken cancellationToken)
        {
            db.Probes.Add(new ReplayProbeRow { Name = name });
            await db.SaveChangesAsync(cancellationToken);
        }
    }
}
