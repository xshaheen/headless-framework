// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Headless.UnitOfWork.Internal;
using Microsoft.EntityFrameworkCore;

namespace Tests;

/// <summary>
/// <c>RunAsync(db, …)</c> while a raw-connection inbox handles a message: a block that would open its own transaction is
/// refused before it runs, and a block that joins a live unit is not.
/// </summary>
public sealed class RawInboxCommandTests : TestBase
{
    [Theory]
    [InlineData(UnitOfWorkScopeOption.JoinIfActive)]
    [InlineData(UnitOfWorkScopeOption.RejectAmbient)]
    public async Task should_refuse_a_block_that_would_open_its_own_transaction(UnitOfWorkScopeOption scopeOption)
    {
        // given
        await using var host = await EfUnitOfWorkHost.CreateAsync();
        await using var session = host.CreateSession();
        var runs = 0;
        using var attempt = RawInboxAttempt.Enter();

        // when
        var act = () =>
            session.Factory.RunAsync(session.Db, (_, _) => Task.FromResult(++runs), scopeOption, AbortToken);

        // then
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage(RawInboxAttempt.RefusalMessage);
        runs.Should().Be(0);
        session.Db.Database.CurrentTransaction.Should().BeNull();
        session.Db.UnitOfWork().Should().BeNull();
    }

    [Fact]
    public async Task should_let_a_block_join_a_live_unit()
    {
        // given
        await using var host = await EfUnitOfWorkHost.CreateAsync();
        await using var session = host.CreateSession();

        // when
        await session.Factory.RunAsync(
            session.Db,
            async (_, ct) =>
            {
                using var attempt = RawInboxAttempt.Enter();
                await session.Factory.RunAsync(
                    session.Db,
                    async (_, token) =>
                    {
                        session.Db.Probes.Add(new ProbeRow { Name = "joined" });
                        await session.Db.SaveChangesAsync(token);
                    },
                    ct
                );
            },
            AbortToken
        );

        // then
        (await host.CountProbeRowsAsync()).Should().Be(1);
    }

    [Fact]
    public async Task should_run_again_on_the_same_context_once_the_attempt_ended()
    {
        // given
        await using var host = await EfUnitOfWorkHost.CreateAsync();
        await using var session = host.CreateSession();
        var command = () => session.Factory.RunAsync(session.Db, (_, _) => Task.FromResult(1), AbortToken);

        using (RawInboxAttempt.Enter())
        {
            await command.Should().ThrowAsync<InvalidOperationException>();
        }

        // when
        var result = await command();

        // then
        result.Should().Be(1);
    }
}
