// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Tests;

/// <summary>
/// The rehearsal of <c>RunAsync(db, …)</c>: what the second pass finds in the change tracker, what it reveals, and the
/// blocks over a context that must not run twice.
/// </summary>
public sealed class EfUnitOfWorkRehearsalTests : TestBase
{
    [Fact]
    public async Task should_start_the_second_pass_on_an_empty_tracker_and_keep_only_its_entities()
    {
        await using var host = await _CreateHostAsync();
        await using var session = host.CreateSession();
        var trackedAtStart = new List<int>();

        await session.Factory.RunAsync(
            session.Db,
            async (_, ct) =>
            {
                trackedAtStart.Add(session.Db.ChangeTracker.Entries().Count());
                session.Db.Probes.Add(new ProbeRow { Name = "row" });
                await session.Db.SaveChangesAsync(ct);
            },
            AbortToken
        );

        trackedAtStart.Should().Equal(0, 0);
        session.Db.ChangeTracker.Entries<ProbeRow>().Should().ContainSingle("the committed pass keeps its entity");
        (await host.CountProbeRowsAsync()).Should().Be(1);
    }

    [Fact]
    public async Task should_show_a_counter_and_an_effect_that_a_retry_would_repeat()
    {
        await using var host = await _CreateHostAsync();
        await using var session = host.CreateSession();
        var counter = 10;
        var emails = new List<string>();

        var stored = await session.Factory.RunAsync(
            session.Db,
            async (_, ct) =>
            {
                // Both live outside the transaction, so the rollback of the first pass cannot undo them.
                counter += 5;
                emails.Add("receipt");
                var row = new ProbeRow { Name = "row", Counter = counter };
                session.Db.Probes.Add(row);
                await session.Db.SaveChangesAsync(ct);

                return row.Counter;
            },
            AbortToken
        );

        stored.Should().Be(20, "the captured counter was incremented by both passes");
        emails.Should().HaveCount(2);
        (await host.CountProbeRowsAsync()).Should().Be(1);
    }

    [Fact]
    public async Task should_run_once_when_a_second_context_on_the_connection_still_tracks_an_entity()
    {
        await using var host = await _CreateHostAsync();
        await using var owner = host.CreateSession();
        await using var sibling = host.CreateSession();
        var passes = 0;

        await owner.Factory.RunAsync(
            owner.Db,
            async (_, ct) =>
            {
                passes++;
                sibling.Db.UnitOfWork().Should().NotBeNull("reading the unit joins the second context");
                sibling.Db.Probes.Add(new ProbeRow { Name = "sibling" });
                await sibling.Db.SaveChangesAsync(ct);
            },
            AbortToken
        );

        passes.Should().Be(1, "clearing another context's tracker could drop changes its caller still holds");
        (await host.CountProbeRowsAsync()).Should().Be(1);
        owner
            .Logs.Should()
            .ContainSingle(entry => entry.EventId.Id == RehearsalHost.NotRehearsedEventId)
            .Which.Message.Should()
            .Contain("A second DbContext");
    }

    [Fact]
    public async Task should_repeat_a_joined_block_only_with_its_owner()
    {
        await using var host = await _CreateHostAsync();
        await using var session = host.CreateSession();
        var ownerPasses = 0;
        var joinedPasses = 0;

        await session.Factory.RunAsync(
            session.Db,
            async (_, ct) =>
            {
                ownerPasses++;
                await session.Factory.RunAsync(session.Db, (_, _) => Task.FromResult(++joinedPasses), ct);
            },
            AbortToken
        );

        ownerPasses.Should().Be(2);
        joinedPasses.Should().Be(2, "a joined block has no transaction of its own to roll back");
    }

    [Fact]
    public async Task should_run_once_when_the_block_joins_the_callers_unit()
    {
        await using var host = await _CreateHostAsync();
        await using var session = host.CreateSession();
        await using var unit = await session.Factory.BeginAsync(session.Db, AbortToken);
        var passes = 0;

        await session.Factory.RunAsync(session.Db, (_, _) => Task.FromResult(++passes), AbortToken);
        await unit.CompleteAsync(AbortToken);

        passes.Should().Be(1);
    }

    private static Task<EfUnitOfWorkHost> _CreateHostAsync()
    {
        return EfUnitOfWorkHost.CreateAsync(static services =>
            // Why a block ran once is a debug entry.
            services.AddRehearsal().AddLogging(static logging => logging.SetMinimumLevel(LogLevel.Debug))
        );
    }
}
