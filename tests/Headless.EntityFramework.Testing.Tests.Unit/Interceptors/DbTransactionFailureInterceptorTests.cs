// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;
using Headless.EntityFramework.Testing;
using Headless.Testing.Tests;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Tests.Interceptors;

public sealed class DbTransactionFailureInterceptorTests : TestBase
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_fail_commit_before_execution_and_allow_subsequent_commits_after_max_failures(bool sync)
    {
        await using var connection = await _OpenSqliteAsync();
        var interceptor = new DbTransactionFailureInterceptor(
            static () => new InvalidOperationException("commit refused"),
            DbTransactionOperation.Commit,
            DbFaultPoint.BeforeExecution,
            maxFailures: 1,
            armed: false
        );

        await using (var db = _CreateContext(connection, interceptor))
        {
            await db.Database.EnsureCreatedAsync(AbortToken);
        }

        interceptor.IsArmed.Should().BeFalse();
        interceptor.MatchedCount.Should().Be(0);
        interceptor.Arm();
        interceptor.IsArmed.Should().BeTrue();

        await using (var db = _CreateContext(connection, interceptor))
        {
            await using var tx = sync
                ? db.Database.BeginTransaction()
                : await db.Database.BeginTransactionAsync(AbortToken);
            db.Items.Add(new Item { Name = "rolled-back" });
            await db.SaveChangesAsync(AbortToken);

            var act = async () =>
            {
                if (sync)
                {
                    tx.Commit();
                }
                else
                {
                    await tx.CommitAsync(AbortToken);
                }
            };

            await act.Should().ThrowExactlyAsync<InvalidOperationException>().WithMessage("commit refused");
        }

        interceptor.Fired.Should().BeTrue();
        interceptor.MatchedCount.Should().Be(1);
        interceptor.FailureCount.Should().Be(1);

        // Second commit succeeds because maxFailures was 1, and first transaction did not commit.
        await using (var db = _CreateContext(connection, interceptor))
        {
            await using var tx = sync
                ? db.Database.BeginTransaction()
                : await db.Database.BeginTransactionAsync(AbortToken);
            db.Items.Add(new Item { Name = "committed" });
            await db.SaveChangesAsync(AbortToken);
            if (sync)
            {
                tx.Commit();
            }
            else
            {
                await tx.CommitAsync(AbortToken);
            }

            var names = await db.Items.Select(x => x.Name).ToListAsync(AbortToken);
            names.Should().Equal("committed");
        }

        interceptor.MatchedCount.Should().Be(2);
        interceptor.FailureCount.Should().Be(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_fail_commit_after_execution_modeling_a_lost_commit_reply(bool sync)
    {
        await using var connection = await _OpenSqliteAsync();
        var interceptor = new DbTransactionFailureInterceptor(
            static () => new IOException("connection reset after commit"),
            DbTransactionOperation.Commit,
            DbFaultPoint.AfterExecution
        );

        await using (var setup = _CreateContext(connection))
        {
            await setup.Database.EnsureCreatedAsync(AbortToken);
        }

        await using (var db = _CreateContext(connection, interceptor))
        {
            await using var tx = sync
                ? db.Database.BeginTransaction()
                : await db.Database.BeginTransactionAsync(AbortToken);
            db.Items.Add(new Item { Name = "durable-despite-lost-reply" });
            await db.SaveChangesAsync(AbortToken);

            var act = async () =>
            {
                if (sync)
                {
                    tx.Commit();
                }
                else
                {
                    await tx.CommitAsync(AbortToken);
                }
            };

            await act.Should().ThrowExactlyAsync<IOException>().WithMessage("connection reset after commit");
        }

        // Because faultPoint was AfterExecution, the row actually committed before throwing.
        await using var verify = _CreateContext(connection);
        (await verify.Items.Select(x => x.Name).ToListAsync(AbortToken)).Should().Equal("durable-despite-lost-reply");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_fail_begin_and_rollback_before_and_after_execution(bool sync)
    {
        await using var connection = await _OpenSqliteAsync();

        await using (var setup = _CreateContext(connection))
        {
            await setup.Database.EnsureCreatedAsync(AbortToken);
        }

        // Begin BeforeExecution
        var beginBefore = new DbTransactionFailureInterceptor(
            static () => new InvalidOperationException("begin before"),
            DbTransactionOperation.Begin,
            DbFaultPoint.BeforeExecution
        );
        await using (var db = _CreateContext(connection, beginBefore))
        {
            var act = async () =>
                _ = sync ? db.Database.BeginTransaction() : await db.Database.BeginTransactionAsync(AbortToken);
            await act.Should().ThrowExactlyAsync<InvalidOperationException>().WithMessage("begin before");
        }

        // Begin AfterExecution
        var beginAfter = new DbTransactionFailureInterceptor(
            static () => new InvalidOperationException("begin after"),
            DbTransactionOperation.Begin,
            DbFaultPoint.AfterExecution
        );
        await using (var db = _CreateContext(connection, beginAfter))
        {
            var act = async () =>
                _ = sync ? db.Database.BeginTransaction() : await db.Database.BeginTransactionAsync(AbortToken);
            await act.Should().ThrowExactlyAsync<InvalidOperationException>().WithMessage("begin after");
        }

        // Rollback BeforeExecution & AfterExecution
        foreach (var point in new[] { DbFaultPoint.BeforeExecution, DbFaultPoint.AfterExecution })
        {
            var rollbackFault = new DbTransactionFailureInterceptor(
                () => new InvalidOperationException($"rollback {point}"),
                DbTransactionOperation.Rollback,
                point
            );
            await using var db = _CreateContext(connection, rollbackFault);
            await using var tx = sync
                ? db.Database.BeginTransaction()
                : await db.Database.BeginTransactionAsync(AbortToken);

            var act = async () =>
            {
                if (sync)
                {
                    tx.Rollback();
                }
                else
                {
                    await tx.RollbackAsync(AbortToken);
                }
            };
            await act.Should().ThrowExactlyAsync<InvalidOperationException>().WithMessage($"rollback {point}");
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_fail_savepoint_operations_and_support_skip_disarm_reset_and_predicate(bool sync)
    {
        await using var connection = await _OpenSqliteAsync();
        await using (var setup = _CreateContext(connection))
        {
            await setup.Database.EnsureCreatedAsync(AbortToken);
        }

        // Savepoint Create / RollbackTo / Release across BeforeExecution and AfterExecution
        foreach (var point in new[] { DbFaultPoint.BeforeExecution, DbFaultPoint.AfterExecution })
        {
            var createFault = new DbTransactionFailureInterceptor(
                static () => new InvalidOperationException("sp create"),
                DbTransactionOperation.CreateSavepoint,
                point
            );
            await using (var db = _CreateContext(connection, createFault))
            {
                await using var tx = await db.Database.BeginTransactionAsync(AbortToken);
                var act = async () =>
                {
                    if (sync)
                    {
                        tx.CreateSavepoint("sp1");
                    }
                    else
                    {
                        await tx.CreateSavepointAsync("sp1", AbortToken);
                    }
                };
                await act.Should().ThrowExactlyAsync<InvalidOperationException>().WithMessage("sp create");
            }

            var rollbackFault = new DbTransactionFailureInterceptor(
                static () => new InvalidOperationException("sp rollback"),
                DbTransactionOperation.RollbackToSavepoint,
                point
            );
            await using (var db = _CreateContext(connection, rollbackFault))
            {
                await using var tx = await db.Database.BeginTransactionAsync(AbortToken);
                await tx.CreateSavepointAsync("sp1", AbortToken);
                var act = async () =>
                {
                    if (sync)
                    {
                        tx.RollbackToSavepoint("sp1");
                    }
                    else
                    {
                        await tx.RollbackToSavepointAsync("sp1", AbortToken);
                    }
                };
                await act.Should().ThrowExactlyAsync<InvalidOperationException>().WithMessage("sp rollback");
            }

            var releaseFault = new DbTransactionFailureInterceptor(
                static () => new InvalidOperationException("sp release"),
                DbTransactionOperation.ReleaseSavepoint,
                point
            );
            await using (var db = _CreateContext(connection, releaseFault))
            {
                await using var tx = await db.Database.BeginTransactionAsync(AbortToken);
                await tx.CreateSavepointAsync("sp1", AbortToken);
                var act = async () =>
                {
                    if (sync)
                    {
                        tx.ReleaseSavepoint("sp1");
                    }
                    else
                    {
                        await tx.ReleaseSavepointAsync("sp1", AbortToken);
                    }
                };
                await act.Should().ThrowExactlyAsync<InvalidOperationException>().WithMessage("sp release");
            }
        }

        // skipMatches + shouldFire + Disarm + Reset
        var allowThrow = false;
        var controlled = new DbTransactionFailureInterceptor(
            static () => new InvalidOperationException("controlled"),
            DbTransactionOperation.Commit,
            skipMatches: 1,
            shouldFire: _ => allowThrow
        );

        await using (var db = _CreateContext(connection, controlled))
        {
            // Predicate false -> ignored completely
            await using (var tx = await db.Database.BeginTransactionAsync(AbortToken))
            {
                await tx.CommitAsync(AbortToken);
            }

            controlled.MatchedCount.Should().Be(0);

            // Predicate true -> 1st match skipped (skipMatches = 1)
            allowThrow = true;
            await using (var tx = await db.Database.BeginTransactionAsync(AbortToken))
            {
                await tx.CommitAsync(AbortToken);
            }

            controlled.MatchedCount.Should().Be(1);
            controlled.FailureCount.Should().Be(0);

            // Disarmed -> ignored
            controlled.Disarm();
            await using (var tx = await db.Database.BeginTransactionAsync(AbortToken))
            {
                await tx.CommitAsync(AbortToken);
            }

            controlled.MatchedCount.Should().Be(1);

            // Re-armed -> 2nd match throws
            controlled.Arm();
            await using (var tx = await db.Database.BeginTransactionAsync(AbortToken))
            {
                var act = () => tx.CommitAsync(AbortToken);
                await act.Should().ThrowExactlyAsync<InvalidOperationException>().WithMessage("controlled");
            }

            controlled.FailureCount.Should().Be(1);

            // Reset clears counts so it can fire again
            controlled.Reset();
            controlled.MatchedCount.Should().Be(0);
            controlled.FailureCount.Should().Be(0);
            controlled.Fired.Should().BeFalse();
        }
    }

    [Fact]
    public void should_reject_invalid_constructor_arguments()
    {
        var nullFactory = () => new DbTransactionFailureInterceptor(null!);
        var noneOp = () =>
            new DbTransactionFailureInterceptor(static () => new Exception(), DbTransactionOperation.None);
        var unknownOp = () =>
            new DbTransactionFailureInterceptor(static () => new Exception(), (DbTransactionOperation)(1 << 20));
        var invalidPoint = () =>
            new DbTransactionFailureInterceptor(static () => new Exception(), faultPoint: (DbFaultPoint)99);
        var zeroMax = () => new DbTransactionFailureInterceptor(static () => new Exception(), maxFailures: 0);
        var negativeSkip = () => new DbTransactionFailureInterceptor(static () => new Exception(), skipMatches: -1);

        nullFactory.Should().Throw<ArgumentNullException>();
        noneOp.Should().Throw<ArgumentOutOfRangeException>();
        unknownOp.Should().Throw<ArgumentOutOfRangeException>();
        invalidPoint.Should().Throw<InvalidEnumArgumentException>();
        zeroMax.Should().Throw<ArgumentOutOfRangeException>();
        negativeSkip.Should().Throw<ArgumentOutOfRangeException>();
    }

    private static async Task<SqliteConnection> _OpenSqliteAsync()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(AbortToken);
        return connection;
    }

    private static ProbeDbContext _CreateContext(
        SqliteConnection connection,
        params Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor[] interceptors
    )
    {
        var builder = new DbContextOptionsBuilder<ProbeDbContext>().UseSqlite(connection);

        if (interceptors.Length > 0)
        {
            builder.AddInterceptors(interceptors);
        }

        return new ProbeDbContext(builder.Options);
    }

    private sealed class ProbeDbContext(DbContextOptions<ProbeDbContext> options) : DbContext(options)
    {
        public DbSet<Item> Items => Set<Item>();
    }

    private sealed class Item
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
    }
}
