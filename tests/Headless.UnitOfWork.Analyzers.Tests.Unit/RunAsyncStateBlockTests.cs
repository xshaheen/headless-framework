// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Tests;

namespace Tests;

/// <summary>
/// The rules inside <c>RunAsync(db, state, static (unit, state, token) => …)</c>. A static block cannot capture an
/// injected service, so the receiver arrives in the state, alone or as a member of a tuple or a type of its own.
/// </summary>
public sealed class RunAsyncStateBlockTests : TestBase
{
    private const string _Prelude = """
        using System;
        using System.Net.Http;
        using System.Threading;
        using System.Threading.Tasks;
        using Headless.DistributedLocks;
        using Headless.Emails;
        using Headless.Features;
        using Headless.Fencing;
        using Headless.Idempotency;
        using Headless.Jobs;
        using Headless.Messaging;
        using Headless.Permissions;
        using Headless.Sequences;
        using Headless.Settings;
        using Headless.UnitOfWork;
        using Microsoft.EntityFrameworkCore;

        public sealed record OrderPlaced(int Id);

        """;

    [Theory]
    [InlineData("HF2001", "IBus", "PublishAsync(new OrderPlaced(1), token)")]
    [InlineData("HF2001", "IQueue", "EnqueueAsync(new OrderPlaced(1), token)")]
    [InlineData("HF2002", "IJobScheduler", "EnqueueAsync(new OrderPlaced(1), token)")]
    [InlineData("HF2003", "IDistributedLock", "AcquireAsync(\"orders:1\", cancellationToken: token)")]
    [InlineData("HF2004", "IFencedLeases", "GrantAsync(\"import\", \"file-1\", TimeSpan.FromMinutes(1), token)")]
    [InlineData("HF2005", "IIdempotentOperations", "ReleaseAsync(default!, token)")]
    [InlineData(
        "HF2010",
        "ISettingManager",
        "SetForTenantAndCommitAsync(new Setting<int>(\"limit\", SettingScope.Tenant), 5, \"t1\", token)"
    )]
    [InlineData("HF2008", "IJobScheduler", "CancelAsync(Guid.Empty, token)")]
    public async Task should_report_an_autonomous_write_whose_receiver_comes_from_the_state(
        string rule,
        string receiver,
        string call
    )
    {
        var diagnostics = await AnalyzerHarness.AnalyzeAsync(
            _Prelude
                + $$"""
                public sealed record State({{receiver}} Service);

                public sealed class Handler({{receiver}} service, IUnitOfWorkFactory factory)
                {
                    public async Task Handle(DbContext db, CancellationToken ct)
                    {
                        await factory.RunAsync(db, service, static async (unit, service, token) => { await service.{{call}}; }, ct);
                        await factory.RunAsync(db, (service, 1), static async (unit, state, token) => { await state.service.{{call}}; }, ct);
                        await factory.RunAsync(
                            db,
                            new State(service),
                            static async (unit, state, token) => { await state.Service.{{call}}; return 1; },
                            ct
                        );
                    }
                }
                """,
            AbortToken
        );

        diagnostics.Should().HaveCount(3).And.OnlyContain(diagnostic => diagnostic.Id == rule);
        diagnostics
            .Should()
            .AllSatisfy(static diagnostic =>
                diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain("'unit")
            );
    }

    [Fact]
    public async Task should_move_a_publish_from_the_state_onto_the_unit()
    {
        var fixedSource = await AnalyzerHarness.FixAllAsync(
            _Prelude
                + """
                public sealed class Handler(IBus bus, IUnitOfWorkFactory factory)
                {
                    public Task Handle(DbContext db, int id, CancellationToken ct) =>
                        factory.RunAsync(
                            db,
                            (bus, id),
                            static async (unit, state, token) => await state.bus.PublishAsync(new OrderPlaced(state.id), token),
                            ct
                        );
                }
                """,
            AbortToken
        );

        fixedSource.Should().Contain("await unit.Outbox.PublishAsync(new OrderPlaced(state.id), token)");
    }

    [Theory]
    [InlineData("IEmailSender", "SendAsync(default!, token)")]
    [InlineData("HttpClient", "PostAsync(\"/charges\", null, token)")]
    public async Task should_report_a_send_through_the_state(string receiver, string call)
    {
        var diagnostics = await AnalyzerHarness.AnalyzeAsync(
            _Prelude
                + $$"""
                public sealed class Handler({{receiver}} sender, IUnitOfWorkFactory factory)
                {
                    public async Task Handle(DbContext db, CancellationToken ct)
                    {
                        await factory.RunAsync(db, sender, static async (unit, sender, token) => { await sender.{{call}}; }, ct);
                        await factory.RunAsync(db, (sender, 1), static async (unit, state, token) => { await state.sender.{{call}}; return 1; }, ct);
                    }
                }
                """,
            AbortToken
        );

        diagnostics.Should().HaveCount(2).And.OnlyContain(static diagnostic => diagnostic.Id == "HF2007");
    }

    [Theory]
    [InlineData("await factory.RunAsync(db, 1, static (unit, state, token) => Task.CompletedTask, ct);")]
    [InlineData(
        "var saved = await factory.RunAsync(db, 1, static (unit, state, token) => Task.FromResult(state), ct);"
    )]
    public async Task should_report_an_enqueue_after_a_state_block(string block)
    {
        var diagnostics = await AnalyzerHarness.AnalyzeAsync(
            _Prelude
                + $$"""
                public sealed class Handler(IQueue queue, IUnitOfWorkFactory factory)
                {
                    public async Task Handle(DbContext db, CancellationToken ct)
                    {
                        {{block}}
                        await queue.EnqueueAsync(new OrderPlaced(1), ct);
                    }
                }
                """,
            AbortToken
        );

        diagnostics.Should().ContainSingle().Which.Id.Should().Be("HF2009");
    }

    [Fact]
    public async Task should_not_report_an_outer_unit_that_a_static_block_cannot_capture()
    {
        var diagnostics = await AnalyzerHarness.AnalyzeAsync(
            _Prelude
                + """
                public sealed class Handler(IBus bus)
                {
                    public Task Handle(IUnitOfWork unit, CancellationToken ct) =>
                        InBackgroundAsync(bus, static async (bus, token) => await bus.PublishAsync(new OrderPlaced(1), token), ct);

                    private static Task InBackgroundAsync<T>(T state, Func<T, CancellationToken, Task> work, CancellationToken ct) =>
                        work(state, ct);
                }
                """,
            AbortToken
        );

        diagnostics.Should().BeEmpty();
    }
}
