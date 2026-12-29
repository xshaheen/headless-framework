// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;

namespace Tests.UnitOfWork;

/// <summary>HF2009: a message or a job enqueued after a block that owned a transaction, in the same method.</summary>
public sealed class HF2009EnqueueAfterBlockTests : TestBase
{
    private const string _Usings = """
        using System;
        using System.Linq;
        using System.Threading;
        using System.Threading.Tasks;
        using Headless.Jobs;
        using Headless.Messaging;
        using Headless.Primitives;
        using Headless.UnitOfWork;
        using Microsoft.EntityFrameworkCore;
        using NSubstitute;

        public sealed record OrderPlaced(int Id);

        public static class OrderTopics
        {
            public static readonly SignalTopic<OrderPlaced> Placed = new("orders.placed");
            public static readonly CommittedTopic<OrderPlaced> Committed = new("orders.placed");
        }

        public sealed class ReportJob : TimeJobEntity<ReportJob>;

        public sealed class NightlyJob : CronJobEntity;

        """;

    private const string _Block = "await factory.RunAsync(db, Save, cancellationToken: ct);";
    private const string _ResultBlock = "var result = await factory.RunAsync(db, Place, cancellationToken: ct);";
    private const string _FoundBlock = "var order = await factory.RunAsync(db, Find, cancellationToken: ct);";
    private const string _IdBlock = "var id = await factory.RunAsync(db, FindId, cancellationToken: ct);";
    private const string _Enqueue = "await queue.EnqueueAsync(OrderTopics.Placed, new OrderPlaced(1), ct);";

    [Theory]
    [InlineData("await queue.EnqueueAsync(OrderTopics.Placed, new OrderPlaced(1), ct);", "unit.Outbox.EnqueueAsync")]
    [InlineData("await jobs.EnqueueAsync(new OrderPlaced(1), ct);", "unit.Jobs.EnqueueAsync")]
    [InlineData(
        "await jobs.ScheduleAfterAsync(new OrderPlaced(1), TimeSpan.Zero, ct);",
        "unit.Jobs.ScheduleAfterAsync"
    )]
    [InlineData("await timeJobs.AddAsync(new ReportJob(), ct);", "unit.TimeJobs<ReportJob>().AddAsync")]
    [InlineData("await cronJobs.AddAsync(new NightlyJob(), ct);", "unit.CronJobs<NightlyJob>().AddAsync")]
    public async Task should_report_an_enqueue_after_a_block_and_name_the_enlisted_member(string call, string member)
    {
        var diagnostics = await _AnalyzeAsync(_Block + call);

        diagnostics.Should().ContainSingle();
        diagnostics[0].Id.Should().Be("HF2009");
        diagnostics[0].GetMessage(CultureInfo.InvariantCulture).Should().Contain($"'{member}'");
    }

    [Theory]
    [InlineData(_Block + "Console.WriteLine(); " + _Enqueue)]
    [InlineData(_Block + "if (flag) { " + _Enqueue + " }")]
    [InlineData(_Block + "foreach (var id in ids) { " + _Enqueue + " }")]
    [InlineData(_Block + "try { " + _Enqueue + " } catch (Exception) { Console.WriteLine(); }")]
    [InlineData(_Block + "if (flag) return; " + _Enqueue)]
    [InlineData("try { " + _Block + " } catch (Exception) { return; } " + _Enqueue)]
    [InlineData("try { " + _Block + _Enqueue + " } finally { Console.WriteLine(); }")]
    [InlineData(
        "await queue.EnqueueAsync(OrderTopics.Placed, await factory.RunAsync(db, Find, cancellationToken: ct) ?? new OrderPlaced(1), ct);"
    )]
    [InlineData("await using (var owned = db) { " + _Block + " } " + _Enqueue)]
    // The path on which the block succeeded.
    [InlineData(_ResultBlock + _Enqueue)]
    [InlineData(_ResultBlock + "if (result.TryGetError(out var error)) return; " + _Enqueue)]
    [InlineData(_ResultBlock + "if (!result.IsSuccess) { return; } " + _Enqueue)]
    [InlineData(_ResultBlock + "if (result.IsSuccess) { " + _Enqueue + " }")]
    [InlineData(_ResultBlock + "if (result.IsSuccess && flag) { " + _Enqueue + " }")]
    [InlineData(_ResultBlock + "if (!result.IsSuccess || flag) { return; } " + _Enqueue)]
    [InlineData(_ResultBlock + "if (!result.IsSuccess) { Console.WriteLine(); } else { " + _Enqueue + " }")]
    [InlineData("if ((await factory.RunAsync(db, Place, cancellationToken: ct)).IsSuccess) { " + _Enqueue + " }")]
    [InlineData("if (!(await factory.RunAsync(db, Place, cancellationToken: ct)).IsSuccess) { return; } " + _Enqueue)]
    [InlineData(_FoundBlock + "if (order is null) return; " + _Enqueue)]
    [InlineData(_FoundBlock + "if (order != null) { " + _Enqueue + " }")]
    [InlineData(_FoundBlock + "if (order is { } found) { " + _Enqueue + " }")]
    [InlineData(_FoundBlock + "if (order is not { } found) return; " + _Enqueue)]
    [InlineData(_ResultBlock + "if (result is { IsSuccess: true }) { " + _Enqueue + " }")]
    [InlineData("using (scope) { " + _ResultBlock + " if (!result.IsSuccess) return; } " + _Enqueue)]
    [InlineData("using (scope) { " + _ResultBlock + " if (flag) return; } " + _Enqueue)]
    [InlineData(_ResultBlock + "foreach (var id in ids) { if (id == 0) return; } " + _Enqueue)]
    [InlineData(
        "_last = await factory.RunAsync(db, Place, cancellationToken: ct); if (!_last.IsSuccess) return; " + _Enqueue
    )]
    [InlineData(_ResultBlock + "if (flag) { return; } else if (!result.IsSuccess) { return; } " + _Enqueue)]
    [InlineData(_ResultBlock + "if (flag) { if (!result.IsSuccess) return; } else { return; } " + _Enqueue)]
    // The choice has nothing to do with the block.
    [InlineData(_ResultBlock + "switch (flag) { case true: " + _Enqueue + " break; }")]
    [InlineData(_Block + "_ = flag switch { true => await jobs.EnqueueAsync(new OrderPlaced(1), ct), _ => default };")]
    [InlineData(_Block + "_ = known ?? await jobs.EnqueueAsync(new OrderPlaced(1), ct);")]
    [InlineData(_Block + "known ??= await jobs.EnqueueAsync(new OrderPlaced(1), ct);")]
    [InlineData(_ResultBlock + "for (var next = 0; next < ids.Length; next++) { " + _Enqueue + " }")]
    public async Task should_report_wherever_the_block_has_committed(string body) =>
        (await _AnalyzeAsync(body)).Should().ContainSingle().Which.Id.Should().Be("HF2009");

    [Theory]
    // A signal, and an operation that creates nothing.
    [InlineData(_Block + "await bus.PublishAsync(OrderTopics.Placed, new OrderPlaced(1), ct);")]
    [InlineData(_Block + "await jobs.CancelAsync(Guid.Empty, ct);")]
    // The block failed on this path, so it could not have kept the enqueue.
    [InlineData(_ResultBlock + "if (result.TryGetError(out var error)) { " + _Enqueue + " }")]
    [InlineData(_ResultBlock + "if (!result.IsSuccess) { " + _Enqueue + " }")]
    [InlineData(_ResultBlock + "if (result.IsSuccess) return; " + _Enqueue)]
    [InlineData(_FoundBlock + "if (order is null) { " + _Enqueue + " }")]
    [InlineData("try { " + _Block + " } catch (Exception) { " + _Enqueue + " }")]
    [InlineData("try { " + _Block + " } finally { " + _Enqueue + " }")]
    [InlineData(_ResultBlock + "if (result is { IsSuccess: false }) { " + _Enqueue + " }")]
    [InlineData("using (scope) { " + _ResultBlock + " if (result.IsSuccess) return; } " + _Enqueue)]
    [InlineData("{ " + _ResultBlock + " if (result.IsSuccess) { return; } } " + _Enqueue)]
    [InlineData("try { " + _ResultBlock + " if (result.IsSuccess) return; } catch (Exception) { throw; } " + _Enqueue)]
    [InlineData("do { " + _ResultBlock + " if (result.IsSuccess) return; } while (flag); " + _Enqueue)]
    [InlineData("do { " + _ResultBlock + " if (!result.IsSuccess) break; return; } while (flag); " + _Enqueue)]
    [InlineData(_ResultBlock + "if (flag) { if (result.IsSuccess) return; } " + _Enqueue)]
    [InlineData(_ResultBlock + "if (flag) { return; } else if (result.IsSuccess) { return; } " + _Enqueue)]
    [InlineData(_ResultBlock + "if (flag) { if (result.IsSuccess) return; } else { return; } " + _Enqueue)]
    [InlineData(_ResultBlock + "try { if (result.IsSuccess) return; } finally { Console.WriteLine(); } " + _Enqueue)]
    // The result is kept outside a local.
    [InlineData(
        "_last = await factory.RunAsync(db, Place, cancellationToken: ct); if (!_last.IsSuccess) { " + _Enqueue + " }"
    )]
    [InlineData(
        "this._last = await factory.RunAsync(db, Place, cancellationToken: ct); if (!this._last.IsSuccess) { "
            + _Enqueue
            + " }"
    )]
    [InlineData(
        "kept = await factory.RunAsync(db, Place, cancellationToken: ct); if (!kept.IsSuccess) { " + _Enqueue + " }"
    )]
    [InlineData(
        "string? error; int id; (id, error) = await factory.RunAsync(db, Pair, cancellationToken: ct); if (error is not null) { "
            + _Enqueue
            + " }"
    )]
    // A part of the result can say the opposite of the whole.
    [InlineData(_ResultBlock + "result.TryGetError(out var error); if (error is not null) { " + _Enqueue + " }")]
    // The condition reads the result, and it could mean either.
    [InlineData(_FoundBlock + "if (order?.Id == 5) { " + _Enqueue + " }")]
    [InlineData(_ResultBlock + "var failed = !result.IsSuccess; if (failed) { " + _Enqueue + " }")]
    [InlineData(_ResultBlock + "if (result.IsSuccess || flag) { " + _Enqueue + " }")]
    [InlineData(_FoundBlock + "switch (order) { case null: " + _Enqueue + " break; }")]
    [InlineData(_ResultBlock + "switch (result.IsSuccess) { case false: " + _Enqueue + " break; }")]
    [InlineData(_ResultBlock + "switch (result.IsSuccess) { case true: return; } " + _Enqueue)]
    [InlineData(
        _ResultBlock
            + "_ = result.IsSuccess switch { false => await jobs.EnqueueAsync(new OrderPlaced(1), ct), _ => default };"
    )]
    [InlineData(_ResultBlock + "switch (flag) { case true when !result.IsSuccess: " + _Enqueue + " break; }")]
    [InlineData(_ResultBlock + "switch (flag) { case true when result.IsSuccess: return; } " + _Enqueue)]
    [InlineData(
        _ResultBlock
            + "_ = flag switch { true when !result.IsSuccess => await jobs.EnqueueAsync(new OrderPlaced(1), ct), _ => default };"
    )]
    [InlineData(_ResultBlock + "for (; !result.IsSuccess; ) { " + _Enqueue + " }")]
    // Only a block that returned nothing gets to the fallback.
    [InlineData(
        "_ = await factory.RunAsync(db, FindId, cancellationToken: ct) ?? await jobs.EnqueueAsync(new OrderPlaced(1), ct);"
    )]
    [InlineData(_IdBlock + "_ = id ?? await jobs.EnqueueAsync(new OrderPlaced(1), ct);")]
    [InlineData(_IdBlock + "id ??= await jobs.EnqueueAsync(new OrderPlaced(1), ct);")]
    [InlineData(
        "var full = false; await factory.RunAsync(db, async (unit, _) => { await Task.Yield(); full = true; }, cancellationToken: ct); if (full) { "
            + _Enqueue
            + " }"
    )]
    // The block may not have run, or may have failed unseen.
    [InlineData("if (flag) { " + _Block + " } " + _Enqueue)]
    [InlineData("foreach (var id in ids) { " + _Block + " } " + _Enqueue)]
    [InlineData("try { " + _Block + " } catch (Exception) { Console.WriteLine(); } " + _Enqueue)]
    // Not after the block, or not in the same function.
    [InlineData(_Enqueue + _Block)]
    [InlineData(
        _Block
            + "Func<Task> later = () => queue.EnqueueAsync(OrderTopics.Placed, new OrderPlaced(1), ct); GC.KeepAlive(later);"
    )]
    // This overload takes no database, so nothing committed.
    [InlineData("await factory.RunAsync(async (unit, _) => { await Task.Yield(); }, ct); " + _Enqueue)]
    public async Task should_not_report_where_the_enqueue_is_right_or_the_rule_cannot_tell(string body) =>
        (await _AnalyzeAsync(body)).Should().BeEmpty();

    [Fact]
    public async Task should_leave_an_enqueue_with_a_unit_in_scope_to_its_own_rule()
    {
        var diagnostics = await _AnalyzeAsync(
            "await factory.RunAsync(db, async (unit, token) => { "
                + "await factory.RunAsync(db, Save, cancellationToken: token); "
                + _Enqueue
                + " }, cancellationToken: ct);"
        );

        diagnostics.Should().ContainSingle().Which.Id.Should().Be("HF2001");
    }

    [Theory]
    [InlineData("await queue.Received(1).EnqueueAsync(OrderTopics.Placed, new OrderPlaced(1), ct);")]
    [InlineData("await jobs.DidNotReceiveWithAnyArgs().EnqueueAsync(new OrderPlaced(1), ct);")]
    public async Task should_not_report_a_check_of_a_mock(string check)
    {
        (await _AnalyzeAsync(_Block + check)).Should().BeEmpty();
    }

    private static Task<ImmutableArray<Diagnostic>> _AnalyzeAsync(string body) =>
        AnalyzerHarness.AnalyzeAsync(
            _Usings
                + $$"""
                public sealed class Handler(
                    IUnitOfWorkFactory factory,
                    IBus bus,
                    IQueue queue,
                    IJobScheduler jobs,
                    ITimeJobManager<ReportJob> timeJobs,
                    ICronJobManager<NightlyJob> cronJobs
                )
                {
                    private Result<OrderPlaced> _last = new OrderPlaced(1);

                    private static Task<(int Id, string? Error)> Pair(IUnitOfWork unit, CancellationToken token) =>
                        Task.FromResult<(int, string?)>((1, null));

                    private static Task Save(IUnitOfWork unit, CancellationToken token) => Task.CompletedTask;

                    private static Task<Result<OrderPlaced>> Place(IUnitOfWork unit, CancellationToken token) =>
                        Task.FromResult<Result<OrderPlaced>>(new OrderPlaced(1));

                    private static Task<OrderPlaced?> Find(IUnitOfWork unit, CancellationToken token) =>
                        Task.FromResult<OrderPlaced?>(null);

                    private static Task<Guid?> FindId(IUnitOfWork unit, CancellationToken token) =>
                        Task.FromResult<Guid?>(null);

                    public async Task Handle(
                        DbContext db,
                        int[] ids,
                        bool flag,
                        IDisposable scope,
                        Result<OrderPlaced> kept,
                        Guid? known,
                        CancellationToken ct
                    )
                    {
                        {{body}}
                    }
                }
                """,
            AbortToken
        );
}
