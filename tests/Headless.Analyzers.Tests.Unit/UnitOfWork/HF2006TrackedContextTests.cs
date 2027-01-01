// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;

namespace Tests.UnitOfWork;

/// <summary>
/// HF2006 reports a unit of work that begins on a context the same method may already have left tracking entities. Each
/// case is the body of one method that has a factory and a context <c>db</c>.
/// </summary>
public sealed class HF2006TrackedContextTests : TestBase
{
    private const string _Run = "await factory.RunAsync(db, (unit, token) => Task.CompletedTask, ct);";
    private const string _SavingRun =
        "await factory.RunAsync(db, async (unit, token) => { db.Orders.Add(new Order()); await db.SaveChangesAsync(token); }, ct);";

    [Theory]
    [InlineData("db.Add(new Order());")]
    [InlineData("db.Orders.Add(new Order());")]
    [InlineData("db.Set<Order>().AddRange(new Order(), new Order());")]
    [InlineData("db.Orders.Remove(new Order());")]
    [InlineData("db.Orders.Add(flag ? new Order() : new Order { Id = 1 });")]
    [InlineData("await db.SaveChangesAsync(ct);")]
    [InlineData("await db.Orders.FindAsync([1], ct);")]
    [InlineData("var orders = await db.Orders.ToListAsync(ct);")]
    [InlineData("var order = await db.Orders.Where(x => x.Id > 1).OrderBy(x => x.Id).FirstOrDefaultAsync(ct);")]
    [InlineData("if (flag) { db.Orders.Add(new Order()); }")]
    [InlineData("try { db.Orders.Add(new Order()); } finally { GC.KeepAlive(db); }")]
    [InlineData("db.ChangeTracker.Clear(); db.Orders.Add(new Order());")]
    public async Task should_report_a_unit_that_begins_after_the_context_tracked_an_entity(string before)
    {
        var diagnostics = await _AnalyzeAsync($"{before}\n{_Run}");

        _ShouldReport(diagnostics);
    }

    [Theory]
    [InlineData("")]
    [InlineData("db.Orders.Add(new Order()); await db.SaveChangesAsync(ct); db.ChangeTracker.Clear();")]
    [InlineData("var orders = await db.Orders.AsNoTracking().Where(x => x.Id > 1).ToListAsync(ct);")]
    [InlineData("var ids = await db.Orders.Select(x => x.Id).ToListAsync(ct);")]
    [InlineData("if (await db.Orders.AnyAsync(ct)) { return; }")]
    [InlineData("await db.Orders.ExecuteDeleteAsync(ct);")]
    [InlineData("if (flag) { db.Orders.Add(new Order()); await db.SaveChangesAsync(ct); return; }")]
    [InlineData("try { db.Orders.Add(new Order()); } finally { db.ChangeTracker.Clear(); }")]
    [InlineData("other.Orders.Add(new Order());")]
    [InlineData("var names = new List<string>(); names.Add(\"a\"); names.ToList();")]
    [InlineData("db.Orders.Add(new Order()); db = new ShopDbContext();")]
    public async Task should_not_report_a_unit_that_begins_on_a_context_known_to_track_nothing(string before)
    {
        var diagnostics = await _AnalyzeAsync($"{before}\n{_Run}");

        diagnostics.Should().BeEmpty();
    }

    [Fact]
    public async Task should_report_a_second_unit_after_a_block_without_a_unit_that_saved()
    {
        var diagnostics = await _AnalyzeAsync(
            $"await factory.RunAsync(db, async token => {{ db.Orders.Add(new Order()); await db.SaveChangesAsync(token); }}, ct);\n{_Run}"
        );

        _ShouldReport(diagnostics);
    }

    [Fact]
    public async Task should_report_a_second_unit_after_a_block_that_saved()
    {
        var diagnostics = await _AnalyzeAsync($"{_SavingRun}\n{_Run}");

        _ShouldReport(diagnostics);
        diagnostics[0].Location.GetLineSpan().StartLinePosition.Line.Should().Be(_FirstBodyLine + 1);
    }

    [Fact]
    public async Task should_not_report_a_second_unit_when_the_first_block_or_the_code_between_clears_the_tracker()
    {
        var between = await _AnalyzeAsync($"{_SavingRun}\ndb.ChangeTracker.Clear();\n{_Run}");
        var inside = await _AnalyzeAsync(
            $$"""
            await factory.RunAsync(db, async (unit, token) =>
            {
                db.Orders.Add(new Order());
                await db.SaveChangesAsync(token);
                db.ChangeTracker.Clear();
            }, ct);
            {{_Run}}
            """
        );
        var tracksNothing = await _AnalyzeAsync($"{_Run}\n{_Run}");

        between.Should().BeEmpty();
        inside.Should().BeEmpty();
        tracksNothing.Should().BeEmpty();
    }

    [Fact]
    public async Task should_report_a_unit_that_begins_again_in_the_next_round_of_a_loop()
    {
        var diagnostics = await _AnalyzeAsync($$"""foreach (var id in new[] { 1, 2 }) { {{_SavingRun}} }""");

        _ShouldReport(diagnostics);
    }

    [Fact]
    public async Task should_not_report_a_loop_that_starts_each_round_on_an_empty_tracker()
    {
        var cleared = await _AnalyzeAsync(
            $$"""foreach (var id in new[] { 1, 2 }) { {{_SavingRun}} db.ChangeTracker.Clear(); }"""
        );
        var fresh = await _AnalyzeAsync(
            """
            foreach (var id in new[] { 1, 2 })
            {
                await using var scoped = new ShopDbContext();
                await factory.RunAsync(scoped, async (unit, token) =>
                {
                    scoped.Orders.Add(new Order());
                    await scoped.SaveChangesAsync(token);
                }, ct);
            }
            """
        );

        cleared.Should().BeEmpty();
        fresh.Should().BeEmpty();
    }

    [Fact]
    public async Task should_not_report_a_block_that_may_join_the_unit_in_scope()
    {
        var diagnostics = await _AnalyzeAsync(
            """
            await factory.RunAsync(db, async (outer, token) =>
            {
                db.Orders.Add(new Order());
                await factory.RunAsync(db, (unit, inner) => Task.CompletedTask, token);
            }, ct);
            """
        );

        diagnostics.Should().BeEmpty();
    }

    [Fact]
    public async Task should_report_once_inside_a_lambda_and_a_local_function()
    {
        var lambda = await _AnalyzeAsync(
            $$"""
            Func<Task> work = async () => { db.Orders.Add(new Order()); {{_Run}} };
            await work();
            """
        );
        var localFunction = await _AnalyzeAsync(
            $$"""
            await WorkAsync();
            async Task WorkAsync() { db.Orders.Add(new Order()); {{_Run}} }
            """
        );

        _ShouldReport(lambda);
        _ShouldReport(localFunction);
    }

    [Theory]
    [InlineData(
        "await factory.RunOrConflictAsync(db, (unit, token) => Task.CompletedTask, \"ix\", (context, token) => Task.FromResult<Headless.Primitives.ConflictError?>(null), ct);"
    )]
    [InlineData(
        "await factory.RunOrResolveAsync(db, (unit, token) => Task.FromResult(1), (context, violation, token) => Task.FromResult<Headless.EntityFramework.ConstraintResolution<int>?>(null), ct);"
    )]
    public async Task should_report_the_run_members_that_resolve_a_constraint_violation(string run)
    {
        var tracked = await _AnalyzeAsync($"db.Orders.Add(new Order());\n{run}");
        var empty = await _AnalyzeAsync(run);

        _ShouldReport(tracked);
        empty.Should().BeEmpty();
    }

    [Fact]
    public async Task should_follow_a_context_held_by_a_field_or_a_primary_constructor()
    {
        var diagnostics = await AnalyzerHarness.AnalyzeAsync(
            _Usings
                + """
                public sealed class Seeder(IUnitOfWorkFactory factory, ShopDbContext context)
                {
                    private readonly ShopDbContext _db = context;

                    public async Task Parameter(CancellationToken ct)
                    {
                        context.Orders.Add(new Order());
                        await factory.RunAsync(context, (unit, token) => Task.CompletedTask, ct);
                    }

                    public async Task Field(CancellationToken ct)
                    {
                        this._db.Orders.Add(new Order());
                        await factory.RunAsync(_db, (unit, token) => Task.CompletedTask, ct);
                    }
                }
                """,
            AbortToken
        );

        diagnostics.Should().HaveCount(2);
        diagnostics[0].GetMessage().Should().Contain("'context.ChangeTracker.Clear()'");
        diagnostics[1].GetMessage().Should().Contain("'_db.ChangeTracker.Clear()'");
    }

    [Theory]
    [InlineData(
        "db.Orders.Add(new Order()); try { GC.KeepAlive(db); } catch { await factory.RunAsync(db, (unit, token) => Task.CompletedTask, ct); }"
    )]
    [InlineData(
        "try { db.Orders.Add(new Order()); } catch { await factory.RunAsync(db, (unit, token) => Task.CompletedTask, ct); }"
    )]
    [InlineData(
        "try { db.Orders.Add(new Order()); GC.KeepAlive(db); db.ChangeTracker.Clear(); } catch { await factory.RunAsync(db, (unit, token) => Task.CompletedTask, ct); }"
    )]
    [InlineData(
        "try { db.Orders.Add(new Order()); } catch (Exception) when (flag) { await factory.RunAsync(db, (unit, token) => Task.CompletedTask, ct); }"
    )]
    [InlineData(
        "try { db.Orders.Add(new Order()); } finally { await factory.RunAsync(db, (unit, token) => Task.CompletedTask, ct); }"
    )]
    [InlineData(
        "db.Orders.Add(new Order()); try { GC.KeepAlive(db); } finally { await factory.RunAsync(db, (unit, token) => Task.CompletedTask, ct); }"
    )]
    public async Task should_report_a_unit_inside_catch_filter_or_finally_after_tracking(string body)
    {
        var diagnostics = await _AnalyzeAsync(body);

        _ShouldReport(diagnostics);
    }

    [Theory]
    [InlineData(
        "try { GC.KeepAlive(db); } catch { await factory.RunAsync(db, (unit, token) => Task.CompletedTask, ct); }"
    )]
    [InlineData(
        "try { db.Orders.Add(new Order()); } catch { db.ChangeTracker.Clear(); await factory.RunAsync(db, (unit, token) => Task.CompletedTask, ct); }"
    )]
    [InlineData(
        "try { db.Orders.Add(new Order()); } finally { db.ChangeTracker.Clear(); await factory.RunAsync(db, (unit, token) => Task.CompletedTask, ct); }"
    )]
    public async Task should_not_report_a_unit_inside_catch_or_finally_when_context_tracks_nothing(string body)
    {
        var diagnostics = await _AnalyzeAsync(body);

        diagnostics.Should().BeEmpty();
    }

    [Theory]
    [InlineData("try { db.Orders.Add(new Order()); } finally { if (flag) { db.ChangeTracker.Clear(); } }")]
    [InlineData(
        "try { GC.KeepAlive(db); } finally { if (flag) { db.Orders.Add(new Order()); } else { db.ChangeTracker.Clear(); } }"
    )]
    public async Task should_report_a_unit_after_a_finally_that_only_clears_on_one_branch(string before)
    {
        var diagnostics = await _AnalyzeAsync($"{before}\n{_Run}");

        _ShouldReport(diagnostics);
    }

    [Fact]
    public async Task should_not_report_a_unit_after_a_finally_that_clears_on_every_branch()
    {
        var diagnostics = await _AnalyzeAsync(
            $"try {{ db.Orders.Add(new Order()); }} finally {{ if (flag) {{ db.ChangeTracker.Clear(); }} else {{ db.ChangeTracker.Clear(); }} }}\n{_Run}"
        );

        diagnostics.Should().BeEmpty();
    }

    private const string _Usings = """
        using System;
        using System.Collections.Generic;
        using System.Linq;
        using System.Threading;
        using System.Threading.Tasks;
        using Headless.UnitOfWork;
        using Microsoft.EntityFrameworkCore;

        public sealed class Order { public int Id { get; set; } }

        public sealed class ShopDbContext : DbContext { public DbSet<Order> Orders => Set<Order>(); }

        """;

    private const string _MethodStart = """
        public sealed class Handler(IUnitOfWorkFactory factory)
        {
            public async Task Handle(ShopDbContext db, ShopDbContext other, bool flag, CancellationToken ct)
            {

        """;

    private static readonly int _FirstBodyLine = (_Usings + _MethodStart).Count(character => character == '\n');

    private static Task<ImmutableArray<Diagnostic>> _AnalyzeAsync(string body) =>
        AnalyzerHarness.AnalyzeAsync($"{_Usings}{_MethodStart}{body}\n    }}\n}}", AbortToken);

    private static void _ShouldReport(ImmutableArray<Diagnostic> diagnostics)
    {
        var diagnostic = diagnostics.Should().ContainSingle().Which;

        diagnostic.Id.Should().Be("HF2006");
        diagnostic.GetMessage().Should().Contain("'db.ChangeTracker.Clear()'");
    }
}
