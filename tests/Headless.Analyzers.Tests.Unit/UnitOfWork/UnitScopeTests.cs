// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;

namespace Tests.UnitOfWork;

/// <summary>
/// Decides when a unit of work is in scope at a call. HF2001 is the probe rule: every case publishes through
/// <c>IBus</c> and asserts whether, and against which unit, the call is reported.
/// </summary>
public sealed class UnitScopeTests : TestBase
{
    private const string _Usings = """
        using System;
        using System.Data.Common;
        using System.Threading;
        using System.Threading.Tasks;
        using Headless.Jobs;
        using Headless.Messaging;
        using Headless.Primitives;
        using Headless.Settings;
        using Headless.UnitOfWork;
        using Microsoft.EntityFrameworkCore;
        using NSubstitute;

        public sealed record OrderPlaced(int Id);

        public static class OrderTopics
        {
            public static readonly SignalTopic<OrderPlaced> Placed = new("orders.placed");
            public static readonly CommittedTopic<OrderPlaced> Committed = new("orders.placed");
        }

        """;

    [Fact]
    public async Task should_report_a_publish_inside_a_run_async_block()
    {
        var diagnostics = await _AnalyzeAsync(
            """
            public sealed class Handler(IBus bus, IUnitOfWorkFactory factory)
            {
                public Task Handle(DbContext db, CancellationToken ct) =>
                    factory.RunAsync(db, async (unit, token) => await bus.PublishAsync(OrderTopics.Placed, new OrderPlaced(1), token), cancellationToken: ct);
            }
            """
        );

        _ShouldReport(diagnostics, "unit");
    }

    [Theory]
    [InlineData("async token => await bus.PublishAsync(OrderTopics.Placed, new OrderPlaced(1), token)")]
    [InlineData(
        "async token => await Task.WhenAll(Array.ConvertAll(ids, id => bus.PublishAsync(OrderTopics.Placed, new OrderPlaced(id), token)))"
    )]
    public async Task should_report_a_publish_inside_a_block_that_takes_no_unit(string block)
    {
        var diagnostics = await _AnalyzeAsync(
            $$"""
            public sealed class Handler(IBus bus, IUnitOfWorkFactory factory)
            {
                public Task Handle(DbContext db, int[] ids, CancellationToken ct) => factory.RunAsync(db, {{block}}, ct);
            }
            """
        );

        _ShouldReport(diagnostics, "unit");
    }

    [Fact]
    public async Task should_not_report_a_publish_inside_a_run_async_that_is_not_a_unit_of_work()
    {
        var diagnostics = await _AnalyzeAsync(
            """
            public sealed class Handler(IBus bus)
            {
                private static Task RunAsync(DbContext db, Func<CancellationToken, Task> work, CancellationToken ct) => work(ct);

                public Task Handle(DbContext db, CancellationToken ct) =>
                    RunAsync(db, async token => await bus.PublishAsync(OrderTopics.Placed, new OrderPlaced(1), token), ct);
            }
            """
        );

        diagnostics.Should().BeEmpty();
    }

    /// <summary>Every way application code can hold a unit, now that no public member opens one by hand.</summary>
    [Theory]
    [InlineData("Task Handle(CancellationToken ct) => factory.RunAsync(async (unit, token) => { CALL }, ct);")]
    [InlineData(
        "Task Handle(DbContext db, CancellationToken token) => factory.RunAsync(db, async (unit, _) => { CALL }, cancellationToken: token);"
    )]
    [InlineData("async Task Handle(IUnitOfWork unit, CancellationToken token) { CALL }")]
    [InlineData(
        "async Task Handle(DbContext db, Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction tx, CancellationToken token) { await using var unit = factory.Enlist(db, tx); CALL }"
    )]
    [InlineData(
        "async Task Handle(ConsumeContext<OrderPlaced> context, CancellationToken token) { var unit = context.GetRequiredUnitOfWork(); CALL }"
    )]
    [InlineData(
        "async Task Handle(ConsumeContext<OrderPlaced> context, CancellationToken token) { if (context.UnitOfWork is { } unit) { CALL } }"
    )]
    public async Task should_report_a_manager_write_and_a_job_operation_wherever_code_holds_a_unit(string handler)
    {
        const string calls = """
            await settings.SetForTenantAndCommitAsync(Limit, 5, "t1", token);
            await scheduler.CancelAsync(Guid.Empty, token);
            """;

        var diagnostics = await _AnalyzeAsync(
            $$"""
            public sealed class Handler(ISettingManager settings, IJobScheduler scheduler, IUnitOfWorkFactory factory)
            {
                private static readonly Setting<int> Limit = new("Orders.Limit", SettingScope.Tenant);

                public {{handler.Replace("CALL", calls, StringComparison.Ordinal)}}
            }
            """
        );

        diagnostics.Select(diagnostic => diagnostic.Id).Should().BeEquivalentTo("HF2010", "HF2008");
        diagnostics
            .Should()
            .AllSatisfy(diagnostic => diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain("'unit'"));
    }

    [Fact]
    public async Task should_not_report_when_db_unit_of_work_may_be_null()
    {
        var diagnostics = await _AnalyzeAsync(
            """
            public sealed class Handler(IBus bus)
            {
                public async Task Handle(DbContext db)
                {
                    var unit = db.UnitOfWork();
                    await bus.PublishAsync(OrderTopics.Placed, new OrderPlaced(1));
                    GC.KeepAlive(unit);
                }
            }
            """
        );

        diagnostics.Should().BeEmpty();
    }

    [Fact]
    public async Task should_report_when_db_unit_of_work_is_checked_for_null()
    {
        var diagnostics = await _AnalyzeAsync(
            """
            public sealed class Handler(IBus bus)
            {
                public async Task Guarded(DbContext db)
                {
                    var unit = db.UnitOfWork();
                    if (unit is null) return;
                    await bus.PublishAsync(OrderTopics.Placed, new OrderPlaced(1));
                }

                public async Task Thrown(DbContext db)
                {
                    var unit = db.UnitOfWork() ?? throw new InvalidOperationException();
                    await bus.PublishAsync(OrderTopics.Placed, new OrderPlaced(2));
                }
            }
            """
        );

        diagnostics.Should().HaveCount(2);
        diagnostics.Should().AllSatisfy(diagnostic => diagnostic.GetMessage().Should().Contain("'unit.Outbox'"));
    }

    [Fact]
    public async Task should_report_when_connection_unit_of_work_is_checked_for_null()
    {
        var diagnostics = await _AnalyzeAsync(
            """
            public sealed class Handler(IBus bus)
            {
                public async Task Handle(DbConnection connection)
                {
                    if (connection.UnitOfWork() is not { } unit) return;
                    await bus.PublishAsync(OrderTopics.Placed, new OrderPlaced(1));
                }
            }
            """
        );

        _ShouldReport(diagnostics, "unit");
    }

    [Fact]
    public async Task should_report_a_consumer_publish_only_where_the_unit_is_known_not_null()
    {
        var diagnostics = await _AnalyzeAsync(
            """
            public sealed class Consumer(IBus bus) : IConsume<OrderPlaced>
            {
                public async ValueTask<Result> ConsumeAsync(ConsumeContext<OrderPlaced> context, CancellationToken cancellationToken)
                {
                    var unit = context.UnitOfWork;
                    if (unit is not null)
                    {
                        await bus.PublishAsync(OrderTopics.Placed, new OrderPlaced(1), cancellationToken);
                    }

                    await bus.PublishAsync(OrderTopics.Placed, new OrderPlaced(2), cancellationToken);

                    return Result.Success;
                }
            }
            """
        );

        _ShouldReport(diagnostics, "unit");
        _ReportedCall(diagnostics[0]).Should().Contain("OrderPlaced(1)");
    }

    [Fact]
    public async Task should_not_report_inside_a_branch_where_the_unit_is_null()
    {
        var diagnostics = await _AnalyzeAsync(
            """
            public sealed class Handler(IBus bus)
            {
                public async Task Handle(DbContext db)
                {
                    var unit = db.UnitOfWork();
                    if (unit is null)
                    {
                        await bus.PublishAsync(OrderTopics.Placed, new OrderPlaced(1));
                    }
                }
            }
            """
        );

        diagnostics.Should().BeEmpty();
    }

    [Fact]
    public async Task should_report_an_unchecked_nullable_unit_when_nullable_analysis_is_off()
    {
        var diagnostics = await _AnalyzeAsync(
            """
            public sealed class Handler
            {
                private readonly IBus _bus;

                public Handler(IBus bus) => _bus = bus;

                public async Task Handle(DbContext db)
                {
                    var unit = db.UnitOfWork();
                    await _bus.PublishAsync(OrderTopics.Placed, new OrderPlaced(1));
                }
            }
            """,
            NullableContextOptions.Disable
        );

        _ShouldReport(diagnostics, "unit");
    }

    [Fact]
    public async Task should_report_a_unit_captured_by_nested_lambdas()
    {
        var diagnostics = await _AnalyzeAsync(
            """
            public sealed class Handler(IBus bus, IUnitOfWorkFactory factory)
            {
                public Task Handle(DbContext db, CancellationToken ct) =>
                    factory.RunAsync(db, async (unit, token) =>
                    {
                        Func<Task> outer = async () =>
                        {
                            Func<Task> inner = () => bus.PublishAsync(OrderTopics.Placed, new OrderPlaced(1), token);
                            await inner();
                        };

                        await outer();
                    }, cancellationToken: ct);
            }
            """
        );

        _ShouldReport(diagnostics, "unit");
    }

    [Fact]
    public async Task should_report_a_local_function_declared_after_the_unit_and_not_one_declared_before()
    {
        var diagnostics = await _AnalyzeAsync(
            """
            public sealed class Handler(IBus bus)
            {
                public async Task Handle(DbContext db)
                {
                    async Task BeforeAsync() => await bus.PublishAsync(OrderTopics.Placed, new OrderPlaced(1));

                    var unit = db.UnitOfWork() ?? throw new InvalidOperationException();

                    async Task AfterAsync() => await bus.PublishAsync(OrderTopics.Placed, new OrderPlaced(2));

                    await BeforeAsync();
                    await AfterAsync();
                }
            }
            """
        );

        _ShouldReport(diagnostics, "unit");
        _ReportedCall(diagnostics[0]).Should().Contain("OrderPlaced(2)");
    }

    [Fact]
    public async Task should_not_report_a_unit_declared_after_the_call()
    {
        var diagnostics = await _AnalyzeAsync(
            """
            public sealed class Handler(IBus bus, IUnitOfWorkFactory factory)
            {
                public async Task Handle(CancellationToken ct)
                {
                    await bus.PublishAsync(OrderTopics.Placed, new OrderPlaced(1), ct);
                    await using var unit = factory.Enlist(null!);
                }
            }
            """
        );

        diagnostics.Should().BeEmpty();
    }

    [Fact]
    public async Task should_not_report_a_unit_that_is_not_yet_assigned()
    {
        var diagnostics = await _AnalyzeAsync(
            """
            public sealed class Handler(IBus bus, IUnitOfWorkFactory factory)
            {
                public async Task Handle(CancellationToken ct)
                {
                    IUnitOfWork unit;
                    await bus.PublishAsync(OrderTopics.Placed, new OrderPlaced(1), ct);
                    unit = factory.Enlist(null!);
                    await unit.DisposeAsync();
                }
            }
            """
        );

        diagnostics.Should().BeEmpty();
    }

    [Fact]
    public async Task should_not_report_inside_completion_callbacks()
    {
        var diagnostics = await _AnalyzeAsync(
            """
            public sealed class Handler(IBus bus, IUnitOfWorkFactory factory)
            {
                public Task Handle(DbContext db, CancellationToken ct) =>
                    factory.RunAsync(db, (unit, token) =>
                    {
                        unit.OnCompleted(async () => await bus.PublishAsync(OrderTopics.Placed, new OrderPlaced(1)));
                        unit.OnFailed(async failure => await bus.PublishAsync(OrderTopics.Placed, new OrderPlaced(2)));
                        return Task.CompletedTask;
                    }, cancellationToken: ct);
            }
            """
        );

        diagnostics.Should().BeEmpty();
    }

    [Fact]
    public async Task should_report_a_unit_declared_inside_a_completion_callback()
    {
        var diagnostics = await _AnalyzeAsync(
            """
            public sealed class Handler(IBus bus, IUnitOfWorkFactory factory)
            {
                public Task Handle(DbContext db, DbConnection connection, CancellationToken ct) =>
                    factory.RunAsync(db, (unit, token) =>
                    {
                        unit.OnCompleted(async () =>
                        {
                            var next = connection.UnitOfWork();
                            if (next is null) return;
                            await bus.PublishAsync(OrderTopics.Placed, new OrderPlaced(1));
                        });

                        return Task.CompletedTask;
                    }, cancellationToken: ct);
            }
            """
        );

        _ShouldReport(diagnostics, "next");
    }

    [Fact]
    public async Task should_not_report_inside_a_local_function_registered_as_a_completion_callback()
    {
        var diagnostics = await _AnalyzeAsync(
            """
            public sealed class Handler(IBus bus, IUnitOfWorkFactory factory)
            {
                public Task Handle(DbContext db, CancellationToken ct) =>
                    factory.RunAsync(db, (unit, token) =>
                    {
                        unit.OnCompleted(NotifyAsync);
                        return Task.CompletedTask;

                        async ValueTask NotifyAsync() => await bus.PublishAsync(OrderTopics.Placed, new OrderPlaced(1));
                    }, cancellationToken: ct);
            }
            """
        );

        diagnostics.Should().BeEmpty();
    }

    [Fact]
    public async Task should_not_report_inside_a_local_function_registered_as_a_failure_callback()
    {
        var diagnostics = await _AnalyzeAsync(
            """
            public sealed class Handler(IBus bus, IUnitOfWorkFactory factory)
            {
                public Task Handle(DbContext db, CancellationToken ct) =>
                    factory.RunAsync(db, (unit, token) =>
                    {
                        unit.OnFailed(AlertAsync);
                        return Task.CompletedTask;

                        async ValueTask AlertAsync(UnitOfWorkFailure failure) => await bus.PublishAsync(OrderTopics.Placed, new OrderPlaced(1));
                    }, cancellationToken: ct);
            }
            """
        );

        diagnostics.Should().BeEmpty();
    }

    [Fact]
    public async Task should_not_report_inside_a_callback_cast_or_stored_before_registration()
    {
        var diagnostics = await _AnalyzeAsync(
            """
            public sealed class Handler(IBus bus, IUnitOfWorkFactory factory)
            {
                public Task Handle(DbContext db, CancellationToken ct) =>
                    factory.RunAsync(db, (unit, token) =>
                    {
                        unit.OnCompleted((Func<ValueTask>)(async () => await bus.PublishAsync(OrderTopics.Placed, new OrderPlaced(1))));

                        Func<UnitOfWorkFailure, ValueTask> onFailed = async failure => await bus.PublishAsync(OrderTopics.Placed, new OrderPlaced(2));
                        unit.OnFailed(onFailed);

                        return Task.CompletedTask;
                    }, cancellationToken: ct);
            }
            """
        );

        diagnostics.Should().BeEmpty();
    }

    [Fact]
    public async Task should_not_report_inside_a_lambda_created_after_the_unit_completes()
    {
        var diagnostics = await _AnalyzeAsync(
            """
            public sealed class Handler(IBus bus, IUnitOfWorkFactory factory)
            {
                public async Task Handle(CancellationToken ct)
                {
                    await using var unit = factory.Enlist(null!);
                    await unit.CompleteAsync(ct);
                    await Task.Run(() => bus.PublishAsync(OrderTopics.Placed, new OrderPlaced(1), ct));
                }
            }
            """
        );

        diagnostics.Should().BeEmpty();
    }

    [Fact]
    public async Task should_see_completion_across_top_level_statements()
    {
        var diagnostics = await AnalyzerHarness.AnalyzeAsync(
            """
            using System.Threading.Tasks;
            using Headless.Messaging;
            using Headless.UnitOfWork;

            IBus bus = null!;
            IUnitOfWorkFactory factory = null!;

            await using var unit = factory.Enlist(null!);
            await bus.PublishAsync(OrderTopics.Placed, new OrderPlaced(1));
            await unit.CompleteAsync();
            await bus.PublishAsync(OrderTopics.Placed, new OrderPlaced(2));

            public sealed record OrderPlaced(int Id);

            public static class OrderTopics
            {
                public static readonly SignalTopic<OrderPlaced> Placed = new("orders.placed");
                public static readonly CommittedTopic<OrderPlaced> Committed = new("orders.placed");
            }
            """,
            AbortToken,
            outputKind: OutputKind.ConsoleApplication
        );

        _ShouldReport(diagnostics, "unit");
        _ReportedCall(diagnostics[0]).Should().Contain("OrderPlaced(1)");
    }

    [Fact]
    public async Task should_not_name_an_outer_unit_inside_a_static_lambda()
    {
        var diagnostics = await _AnalyzeAsync(
            """
            public sealed class Handler(IBus bus, IUnitOfWorkFactory factory)
            {
                public Task Handle(DbContext db, CancellationToken ct) =>
                    factory.RunAsync(db, async (unit, token) =>
                    {
                        Func<IBus, Task> publish = static b => b.PublishAsync(OrderTopics.Placed, new OrderPlaced(1));
                        await publish(bus);
                    }, cancellationToken: ct);
            }
            """
        );

        diagnostics.Should().BeEmpty();
    }

    [Fact]
    public async Task should_not_name_an_outer_unit_inside_a_static_local_function()
    {
        var diagnostics = await _AnalyzeAsync(
            """
            public sealed class Handler(IBus bus, IUnitOfWorkFactory factory)
            {
                public Task Handle(DbContext db, CancellationToken ct) =>
                    factory.RunAsync(db, async (unit, token) =>
                    {
                        await PublishAsync(bus, token);

                        static Task PublishAsync(IBus b, CancellationToken t) => b.PublishAsync(OrderTopics.Placed, new OrderPlaced(1), t);
                    }, cancellationToken: ct);
            }
            """
        );

        diagnostics.Should().BeEmpty();
    }

    [Fact]
    public async Task should_not_report_after_the_unit_completes_or_rolls_back()
    {
        var diagnostics = await _AnalyzeAsync(
            """
            public sealed class Handler(IBus bus, IUnitOfWorkFactory factory)
            {
                public async Task Completed(CancellationToken ct)
                {
                    await using var unit = factory.Enlist(null!);
                    await unit.CompleteAsync(ct);
                    await bus.PublishAsync(OrderTopics.Placed, new OrderPlaced(1), ct);
                }

                public async Task RolledBack(CancellationToken ct)
                {
                    await using var unit = factory.Enlist(null!);
                    await unit.RollbackAsync().ConfigureAwait(false);
                    await bus.PublishAsync(OrderTopics.Placed, new OrderPlaced(2), ct);
                }
            }
            """
        );

        diagnostics.Should().BeEmpty();
    }

    [Fact]
    public async Task should_not_report_after_a_synchronous_dispose()
    {
        var diagnostics = await _AnalyzeAsync(
            """
            public sealed class Handler(IBus bus, IUnitOfWorkFactory factory)
            {
                public async Task Handle(CancellationToken ct)
                {
                    var unit = factory.Enlist(null!);
                    unit.Dispose();
                    await bus.PublishAsync(OrderTopics.Placed, new OrderPlaced(1), ct);
                }
            }
            """
        );

        diagnostics.Should().BeEmpty();
    }

    [Fact]
    public async Task should_see_completion_earlier_in_the_same_switch_section_only()
    {
        var diagnostics = await _AnalyzeAsync(
            """
            public sealed class Handler(IBus bus, IUnitOfWorkFactory factory)
            {
                public async Task Handle(int kind, CancellationToken ct)
                {
                    await using var unit = factory.Enlist(null!);
                    switch (kind)
                    {
                        case 1:
                            await unit.CompleteAsync(ct);
                            await bus.PublishAsync(OrderTopics.Placed, new OrderPlaced(1), ct);
                            break;
                        case 2:
                            await bus.PublishAsync(OrderTopics.Placed, new OrderPlaced(2), ct);
                            break;
                    }
                }
            }
            """
        );

        diagnostics.Should().ContainSingle();
        _ReportedCall(diagnostics[0]).Should().Contain("OrderPlaced(2)");
    }

    [Fact]
    public async Task should_report_after_an_early_exit_rollback()
    {
        var diagnostics = await _AnalyzeAsync(
            """
            public sealed class Handler(IBus bus, IUnitOfWorkFactory factory)
            {
                public async Task Handle(bool valid, CancellationToken ct)
                {
                    await using var unit = factory.Enlist(null!);

                    if (!valid)
                    {
                        await unit.RollbackAsync();
                        return;
                    }

                    await bus.PublishAsync(OrderTopics.Placed, new OrderPlaced(1), ct);
                    await unit.CompleteAsync(ct);
                }
            }
            """
        );

        _ShouldReport(diagnostics, "unit");
    }

    [Fact]
    public async Task should_name_the_innermost_eligible_unit()
    {
        var diagnostics = await _AnalyzeAsync(
            """
            public sealed class Handler(IBus bus, IUnitOfWorkFactory factory)
            {
                public Task Inner(DbContext db, DbConnection connection, CancellationToken ct) =>
                    factory.RunAsync(db, async (unit, token) =>
                    {
                        var nested = connection.UnitOfWork() ?? throw new InvalidOperationException();
                        await bus.PublishAsync(OrderTopics.Placed, new OrderPlaced(1), token);
                    }, cancellationToken: ct);

                public Task Outer(DbContext db, DbConnection connection, CancellationToken ct) =>
                    factory.RunAsync(db, async (unit, token) =>
                    {
                        var nested = connection.UnitOfWork();
                        await bus.PublishAsync(OrderTopics.Placed, new OrderPlaced(2), token);
                        GC.KeepAlive(nested);
                    }, cancellationToken: ct);
            }
            """
        );

        diagnostics.Should().HaveCount(2);
        diagnostics[0].GetMessage().Should().Contain("'nested.Outbox'");
        diagnostics[1].GetMessage().Should().Contain("'unit.Outbox'");
    }

    [Fact]
    public async Task should_not_treat_a_field_or_primary_constructor_parameter_as_a_unit_in_scope()
    {
        var diagnostics = await _AnalyzeAsync(
            """
            public sealed class Handler(IBus bus, IUnitOfWork unit)
            {
                private readonly IUnitOfWork _held = unit;

                public async Task Handle()
                {
                    await bus.PublishAsync(OrderTopics.Placed, new OrderPlaced(1));
                    GC.KeepAlive(_held);
                }
            }
            """
        );

        diagnostics.Should().BeEmpty();
    }

    [Fact]
    public async Task should_not_report_without_a_unit_in_scope()
    {
        var diagnostics = await _AnalyzeAsync(
            """
            public sealed class Handler(IBus bus)
            {
                public Task Handle(CancellationToken ct) => bus.PublishAsync(OrderTopics.Placed, new OrderPlaced(1), ct);
            }
            """
        );

        diagnostics.Should().BeEmpty();
    }

    [Theory]
    [InlineData("if (ok) { await unit.CompleteAsync(ct); } else { await unit.RollbackAsync(); }")]
    [InlineData("if (ok) await unit.CompleteAsync(ct); else await unit.RollbackAsync();")]
    [InlineData("if (ok) { await unit.CompleteAsync(ct); } else { await unit.RollbackAsync(); return; }")]
    [InlineData("if (ok) { await unit.CompleteAsync(ct); } else { throw new InvalidOperationException(); }")]
    [InlineData(
        "if (ok) { await unit.CompleteAsync(ct); } else if (kind == 1) { await unit.RollbackAsync(); } else { return; }"
    )]
    [InlineData("await (ok ? unit.CompleteAsync(ct) : unit.RollbackAsync());")]
    [InlineData("{ await unit.CompleteAsync(ct).ConfigureAwait(false); }")]
    [InlineData("try { await unit.CompleteAsync(ct); } catch (Exception) { await unit.RollbackAsync(); }")]
    [InlineData("try { GC.KeepAlive(ok); } finally { await unit.DisposeAsync(); }")]
    [InlineData(
        "switch (kind) { case 1: await unit.CompleteAsync(ct); break; case 2: return; default: { await unit.RollbackAsync(); break; } }"
    )]
    [InlineData(
        "switch (kind) { case 1: if (ok) { await unit.CompleteAsync(ct); break; } else { return; } default: await unit.RollbackAsync(); break; }"
    )]
    public async Task should_not_report_after_every_branch_ends_the_unit(string end) =>
        (await _AnalyzeAfterAsync(end)).Should().BeEmpty();

    [Theory]
    [InlineData("if (ok) { await unit.RollbackAsync(); }")]
    [InlineData("if (ok) { await unit.CompleteAsync(ct); } else { GC.KeepAlive(kind); }")]
    [InlineData("if (ok) { return; } else { GC.KeepAlive(kind); }")]
    [InlineData("try { await unit.CompleteAsync(ct); } catch (Exception) { GC.KeepAlive(kind); }")]
    [InlineData("switch (kind) { case 1: await unit.CompleteAsync(ct); break; }")]
    [InlineData(
        "switch (kind) { case 1: if (ok) break; await unit.CompleteAsync(ct); break; default: await unit.RollbackAsync(); break; }"
    )]
    [InlineData(
        "switch (kind) { case 1: if (ok) { break; } else { await unit.CompleteAsync(ct); } break; default: await unit.RollbackAsync(); break; }"
    )]
    [InlineData("Func<ValueTask> later = () => unit.CompleteAsync(ct);")]
    public async Task should_report_when_a_branch_leaves_the_unit_open(string end) =>
        _ShouldReport(await _AnalyzeAfterAsync(end), "unit");

    [Theory]
    [InlineData("unit.OnCompleted(() => NotifyAsync(1)); async ValueTask NotifyAsync(int id) { CALL }")]
    [InlineData("try { await unit.CompleteAsync(ct); } catch (Exception) { CALL throw; }")]
    public async Task should_not_report_where_the_unit_may_have_ended(string body)
    {
        var diagnostics = await _AnalyzeAsync(
            $$"""
            public sealed class Handler(IBus bus)
            {
                public async Task Handle(IUnitOfWork unit, CancellationToken ct)
                {
                    {{body.Replace(
                "CALL",
                "await bus.PublishAsync(OrderTopics.Placed, new OrderPlaced(1));",
                StringComparison.Ordinal
            )}}
                }
            }
            """
        );

        diagnostics.Should().BeEmpty();
    }

    [Theory]
    [InlineData("UnitOfWorkOutbox outbox", "outbox.PublishAsync(OrderTopics.Committed, new OrderPlaced(1))")]
    [InlineData("UnitOfWorkJobs jobs", "jobs.EnqueueAsync(new OrderPlaced(1))")]
    [InlineData("UnitOfWorkSettings settings", "settings.SetForTenantAsync(Limit, 5, \"t1\")")]
    public async Task should_not_report_an_enlisted_receiver_passed_as_a_parameter(string receiver, string call)
    {
        var diagnostics = await _AnalyzeAsync(
            $$"""
            public sealed class Handler
            {
                private static readonly Setting<int> Limit = new("Orders.Limit", SettingScope.Tenant);

                public Task Write(IUnitOfWork unit, {{receiver}}) => {{call}};
            }
            """
        );

        diagnostics.Should().BeEmpty();
    }

    [Theory]
    [InlineData("if (context.UnitOfWork is not null) { CALL }", "context.UnitOfWork")]
    [InlineData("if (context.UnitOfWork is null) return Result.Success; CALL", "context.UnitOfWork")]
    [InlineData(
        "await context.GetRequiredUnitOfWork().Outbox.PublishAsync(OrderTopics.Committed, new OrderPlaced(2), ct); CALL",
        "context.GetRequiredUnitOfWork()"
    )]
    [InlineData(
        "CALL await context.GetRequiredUnitOfWork().Outbox.PublishAsync(OrderTopics.Committed, new OrderPlaced(2), ct);",
        "context.GetRequiredUnitOfWork()"
    )]
    [InlineData(
        "CALL var unit = context.GetRequiredUnitOfWork(); GC.KeepAlive(unit);",
        "context.GetRequiredUnitOfWork()"
    )]
    public async Task should_report_a_consumer_that_proves_its_unit_without_holding_it(string body, string unit)
    {
        foreach (var consumer in _Consumers)
        {
            _ShouldReport(await _AnalyzeConsumerAsync(consumer, body), unit);
        }
    }

    [Theory]
    // The host's inbox guarantee, the storage, and every-instance delivery decide whether this delivery has a unit.
    [InlineData("CALL")]
    [InlineData("if (context.UnitOfWork is null) { CALL }")]
    [InlineData("GC.KeepAlive(context.UnitOfWork); CALL")]
    // The branch without a unit, before a path that requires one.
    [InlineData(
        "if (context.UnitOfWork is null) { CALL return Result.Success; } GC.KeepAlive(context.GetRequiredUnitOfWork());"
    )]
    [InlineData("if (context.UnitOfWork is null) { CALL } else { GC.KeepAlive(context.GetRequiredUnitOfWork()); }")]
    [InlineData("if (ct.CanBeCanceled) { CALL return Result.Success; } GC.KeepAlive(context.GetRequiredUnitOfWork());")]
    [InlineData("CALL if (ct.CanBeCanceled) return Result.Success; GC.KeepAlive(context.GetRequiredUnitOfWork());")]
    [InlineData(
        "try { if (ct.CanBeCanceled) { CALL return Result.Success; } GC.KeepAlive(context.GetRequiredUnitOfWork()); } finally { GC.KeepAlive(ct); }"
    )]
    [InlineData("if (ct.CanBeCanceled) { GC.KeepAlive(context.GetRequiredUnitOfWork()); } CALL")]
    [InlineData("Func<IUnitOfWork> later = () => context.GetRequiredUnitOfWork(); GC.KeepAlive(later); CALL")]
    [InlineData("var unit = context.GetRequiredUnitOfWork(); await unit.RollbackAsync(); CALL")]
    [InlineData("context.GetRequiredUnitOfWork().OnCompleted(async () => { CALL });")]
    public async Task should_not_report_a_consumer_that_does_not_prove_its_unit(string body)
    {
        foreach (var consumer in _Consumers)
        {
            (await _AnalyzeConsumerAsync(consumer, body)).Should().BeEmpty();
        }
    }

    [Fact]
    public async Task should_not_guess_a_consumer_unit_when_nullable_analysis_is_off()
    {
        var diagnostics = await _AnalyzeConsumerAsync(
            _Consumers[0],
            "if (context.UnitOfWork != null) { CALL }",
            NullableContextOptions.Disable
        );

        diagnostics.Should().BeEmpty();
    }

    [Theory]
    [InlineData("NSubstitute.Substitute.For<IUnitOfWork>()", false)]
    [InlineData("FakeItEasy.A.Fake<IUnitOfWork>()", false)]
    [InlineData("new Moq.Mock<IUnitOfWork>().Object", false)]
    [InlineData("Units.A.Fake<IUnitOfWork>()", true)]
    public async Task should_not_report_beside_a_unit_that_a_mocking_library_made(string unit, bool reported)
    {
        var diagnostics = await _AnalyzeMockAsync(
            $"var unit = {unit}; await bus.PublishAsync(OrderTopics.Placed, new OrderPlaced(1), ct);"
        );

        diagnostics.Should().HaveCount(reported ? 1 : 0);
    }

    [Theory]
    [InlineData("await bus.Received(1).PublishAsync(OrderTopics.Placed, new OrderPlaced(1), ct);", false)]
    [InlineData(
        "bus.PublishAsync(OrderTopics.Placed, new OrderPlaced(1), ct).ReturnsForAnyArgs(default(PublishReceipt));",
        false
    )]
    [InlineData("bus.When(b => b.PublishAsync(OrderTopics.Placed, new OrderPlaced(1), ct)).Do(_ => { });", false)]
    [InlineData("new Moq.Mock<IBus>().Verify(b => b.PublishAsync(OrderTopics.Placed, new OrderPlaced(1), ct));", false)]
    [InlineData("FakeItEasy.A.CallTo(() => bus.PublishAsync(OrderTopics.Placed, new OrderPlaced(1), ct));", false)]
    [InlineData("await Substitute.For<IBus>().PublishAsync(OrderTopics.Placed, new OrderPlaced(1), ct);", true)]
    public async Task should_not_report_a_call_that_sets_up_or_checks_a_mock(string call, bool reported)
    {
        var diagnostics = await _AnalyzeMockAsync($"var unit = held; {call}");

        diagnostics.Should().HaveCount(reported ? 1 : 0);
    }

    /// <summary>NSubstitute is the real library. The others are the members the cases call, in the libraries' namespaces.</summary>
    private Task<ImmutableArray<Diagnostic>> _AnalyzeMockAsync(string body) =>
        _AnalyzeAsync(
            $$"""
            public sealed class HandlerTests(IBus bus)
            {
                private static readonly IUnitOfWork held = null!;

                public async Task Test(CancellationToken ct)
                {
                    {{body}}
                }
            }

            namespace FakeItEasy
            {
                public static class A
                {
                    public static T Fake<T>() where T : class => throw new Exception();
                    public static void CallTo<T>(System.Linq.Expressions.Expression<Func<T>> call) => throw new Exception();
                }
            }

            namespace Moq
            {
                public sealed class Mock<T> where T : class
                {
                    public T Object => throw new Exception();
                    public void Verify<TResult>(System.Linq.Expressions.Expression<Func<T, TResult>> call) => throw new Exception();
                }
            }

            namespace Units
            {
                public static class A { public static T Fake<T>() where T : class => throw new Exception(); }
            }
            """
        );

    /// <summary>The two kinds of consumer that can have a unit, as the class header and the method that receives it.</summary>
    private static readonly string[] _Consumers =
    [
        "Consumer(IBus bus) : IConsume<OrderPlaced> { public async ValueTask<Result> ConsumeAsync(ConsumeContext<OrderPlaced> context, CancellationToken ct)",
        "Consumer(IBus bus) { public async ValueTask<Result> ConsumeAsync(ConsumeBatchContext<OrderPlaced> context, CancellationToken ct)",
    ];

    private static Task<ImmutableArray<Diagnostic>> _AnalyzeConsumerAsync(
        string consumer,
        string body,
        NullableContextOptions nullable = NullableContextOptions.Enable
    ) =>
        _AnalyzeAsync(
            $$"""
            public sealed class {{consumer}}
                {
                    {{body.Replace(
                "CALL",
                "await bus.PublishAsync(OrderTopics.Placed, new OrderPlaced(1));",
                StringComparison.Ordinal
            )}}

                    return Result.Success;
                }
            }
            """,
            nullable
        );

    /// <summary>Publishes on its own after <paramref name="end"/> has done something with the unit.</summary>
    private static Task<ImmutableArray<Diagnostic>> _AnalyzeAfterAsync(string end) =>
        _AnalyzeAsync(
            $$"""
            public sealed class Handler(IBus bus)
            {
                public async Task Handle(IUnitOfWork unit, bool ok, int kind, CancellationToken ct)
                {
                    {{end}}
                    await bus.PublishAsync(OrderTopics.Placed, new OrderPlaced(1));
                }
            }
            """
        );

    private static Task<ImmutableArray<Diagnostic>> _AnalyzeAsync(
        string body,
        NullableContextOptions nullable = NullableContextOptions.Enable
    ) => AnalyzerHarness.AnalyzeAsync(_Usings + body, AbortToken, nullable);

    private static void _ShouldReport(ImmutableArray<Diagnostic> diagnostics, string unit)
    {
        diagnostics.Should().ContainSingle();
        diagnostics[0].Id.Should().Be("HF2001");
        diagnostics[0].GetMessage(CultureInfo.InvariantCulture).Should().Contain($"'{unit}.Outbox'");
    }

    private static string _ReportedCall(Diagnostic diagnostic) =>
        diagnostic
            .Location.SourceTree!.ToString()
            .Substring(diagnostic.Location.SourceSpan.Start, diagnostic.Location.SourceSpan.Length);
}
