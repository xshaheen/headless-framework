// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.EntityFramework.Testing;
using Headless.Testing.Tests;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace Tests.Interceptors;

public sealed class EfTestInterceptorsTests : TestBase
{
    [Fact]
    public async Task should_record_and_count_commands_with_parameters_and_clear()
    {
        await using var connection = await _OpenSqliteAsync();
        var recorder = new DbCommandRecorderInterceptor("SELECT", "\"Items\"");

        await using (var db = _CreateContext(connection, recorder))
        {
            await db.Database.EnsureCreatedAsync(AbortToken);
            recorder.Clear();

            db.Items.Add(new Item { Name = "alpha" });
            await db.SaveChangesAsync(AbortToken);
            var target = "alpha";
            var matched = await db.Items.Where(i => i.Name == target).ToListAsync(AbortToken);
            var count = await db.Items.CountAsync(AbortToken);
            _ = db.Items.ToList(); // sync reader
            _ = db.Database.ExecuteSqlRaw("UPDATE \"Items\" SET \"Name\" = 'beta'"); // sync non-query
            await db.Database.ExecuteSqlRawAsync("UPDATE \"Items\" SET \"Name\" = 'gamma'", AbortToken); // async non-query
            _ = db.Items.Count(); // sync reader/scalar

            matched.Should().ContainSingle();
            count.Should().Be(1);
        }

        recorder.AllCount.Should().BeGreaterThanOrEqualTo(7);
        recorder.MatchingCount.Should().BeGreaterThanOrEqualTo(4);
        recorder.Commands.Should().HaveCount(recorder.MatchingCount);
        recorder.Statements.Should().HaveCount(recorder.MatchingCount);
        recorder.Commands[0].Kind.Should().Be(DbCommandKinds.Reader);
        recorder.Commands[0].Parameters.Should().ContainSingle(p => Equals(p.Value, "alpha"));
        recorder.Commands[0][recorder.Commands[0].Parameters[0].Key].Should().Be("alpha");
        recorder.Commands[0][recorder.Commands[0].Parameters[0].Key.TrimStart('@')].Should().Be("alpha");
        recorder.Commands[0]["missing"].Should().BeNull();

        recorder.Clear();
        recorder.AllCount.Should().Be(0);
        recorder.MatchingCount.Should().Be(0);
        recorder.Commands.Should().BeEmpty();
    }

    [Fact]
    public async Task should_record_commands_by_custom_predicate_and_command_kinds()
    {
        await using var connection = await _OpenSqliteAsync();
        var nonQueryRecorder = new DbCommandRecorderInterceptor(
            static cmd => cmd.CommandText.Contains("UPDATE", StringComparison.Ordinal),
            DbCommandKinds.NonQuery
        );

        await using (var db = _CreateContext(connection, nonQueryRecorder))
        {
            await db.Database.EnsureCreatedAsync(AbortToken);
            nonQueryRecorder.Clear();

            db.Items.Add(new Item { Name = "alpha" });
            await db.SaveChangesAsync(AbortToken);
            await db.Database.ExecuteSqlRawAsync("UPDATE \"Items\" SET \"Name\" = 'beta'", AbortToken);
            _ = await db.Items.ToListAsync(AbortToken);
        }

        nonQueryRecorder.MatchingCount.Should().Be(1);
        nonQueryRecorder.Commands.Should().ContainSingle().Which.Kind.Should().Be(DbCommandKinds.NonQuery);
        nonQueryRecorder.AllCount.Should().BeGreaterThanOrEqualTo(3);

        // Parameterless defaults to all kinds; empty params array matches all reads.
        var allCommands = new DbCommandRecorderInterceptor();
        var allReads = new DbCommandRecorderInterceptor(markers: []);

        await using (var db = _CreateContext(connection, allCommands, allReads))
        {
            _ = await db.Items.ToListAsync(AbortToken);
            await db.Database.ExecuteSqlRawAsync("UPDATE \"Items\" SET \"Name\" = 'gamma'", AbortToken);
        }

        allCommands.MatchingCount.Should().Be(2);
        allReads.MatchingCount.Should().Be(1);
        allReads.AllCount.Should().Be(2);
    }

    [Fact]
    public async Task should_fire_save_race_once_with_suppressed_execution_context_and_not_retrigger_on_competing_save()
    {
        await using var connection = await _OpenSqliteAsync();
        var ambient = new AsyncLocal<string?>();
        var interceptor = new SaveChangesRaceInterceptor<Item>();

        await using (var setup = _CreateContext(connection))
        {
            await setup.Database.EnsureCreatedAsync(AbortToken);
        }

        string? observedAmbient = "not-invoked";
        var invocations = 0;

        interceptor.Arm(async ct =>
        {
            Interlocked.Increment(ref invocations);
            observedAmbient = ambient.Value;

            // Competing write on a fresh context sharing the same interceptor must NOT re-trigger it.
            await using var competing = _CreateContext(connection, interceptor);
            competing.Items.Add(new Item { Name = "winner" });
            await competing.SaveChangesAsync(ct);
        });

        ambient.Value = "handler-tenant";

        await using (var db = _CreateContext(connection, interceptor))
        {
            // Non-matching entity (Tag) must not trigger SaveChangesRaceInterceptor<Item>.
            db.Tags.Add(new Tag { Label = "t1" });
            await db.SaveChangesAsync(AbortToken);
            interceptor.Fired.Should().BeFalse();

            // Matching entity (Item) triggers the armed callback once.
            db.Items.Add(new Item { Name = "runner-up" });
            await db.SaveChangesAsync(AbortToken);
        }

        interceptor.Fired.Should().BeTrue();
        invocations.Should().Be(1);
        observedAmbient.Should().BeNull("ExecutionContext.SuppressFlow isolates the competing write");

        await using (var verify = _CreateContext(connection))
        {
            var names = await verify.Items.OrderBy(i => i.Id).Select(i => i.Name).ToListAsync(AbortToken);
            names.Should().Equal("winner", "runner-up");
        }

        // Reset clears Fired and disarms any pending callback.
        interceptor.Arm(() => Task.CompletedTask);
        interceptor.Reset();
        interceptor.Fired.Should().BeFalse();

        await using (var afterReset = _CreateContext(connection, interceptor))
        {
            afterReset.Items.Add(new Item { Name = "third" });
            await afterReset.SaveChangesAsync(AbortToken);
        }

        interceptor.Fired.Should().BeFalse();
    }

    [Fact]
    public async Task should_fire_command_race_once_before_matching_async_command_with_suppressed_execution_context()
    {
        await using var connection = await _OpenSqliteAsync();
        var ambient = new AsyncLocal<string?>();
        var race = new DbCommandRaceInterceptor("SELECT", "\"Items\"");

        await using (var setup = _CreateContext(connection))
        {
            await setup.Database.EnsureCreatedAsync(AbortToken);
        }

        string? observedAmbient = "not-invoked";
        race.Arm(async ct =>
        {
            observedAmbient = ambient.Value;
            await using var competing = _CreateContext(connection, race);
            competing.Items.Add(new Item { Name = "raced-in" });
            await competing.SaveChangesAsync(ct);
        });

        ambient.Value = "outer-scope";

        await using (var db = _CreateContext(connection, race))
        {
            // Reading Tags does not match "Items".
            _ = await db.Tags.ToListAsync(AbortToken);
            race.Fired.Should().BeFalse();

            // Reading Items triggers the race callback BEFORE the SELECT executes, so the query sees "raced-in".
            var names = await db.Items.Select(i => i.Name).ToListAsync(AbortToken);
            names.Should().Equal("raced-in");
        }

        race.Fired.Should().BeTrue();
        observedAmbient.Should().BeNull();

        // Also test NonQuery interception + Reset.
        var writeRace = new DbCommandRaceInterceptor(
            static cmd => cmd.CommandText.Contains("UPDATE", StringComparison.Ordinal),
            DbCommandKinds.NonQuery
        );
        var ran = false;
        writeRace.Arm(() =>
        {
            ran = true;
            return Task.CompletedTask;
        });
        writeRace.Reset();

        await using (var db = _CreateContext(connection, writeRace))
        {
            await db.Database.ExecuteSqlRawAsync("UPDATE \"Items\" SET \"Name\" = 'updated'", AbortToken);
        }

        ran.Should().BeFalse();
        writeRace.Fired.Should().BeFalse();

        writeRace.Arm(() =>
        {
            ran = true;
            return Task.CompletedTask;
        });

        await using (var db = _CreateContext(connection, writeRace))
        {
            await db.Database.ExecuteSqlRawAsync("UPDATE \"Items\" SET \"Name\" = 'updated-2'", AbortToken);
        }

        ran.Should().BeTrue();
        writeRace.Fired.Should().BeTrue();
    }

    [Fact]
    public async Task should_fire_command_race_after_execution_for_reader_non_query_and_scalar()
    {
        // Use a temp-file SQLite database in WAL mode so a competing write commits concurrently on its own connection
        // while the caller's DbDataReader still reads its pre-race snapshot (just like PostgreSQL / SQL Server).
        var dbPath = Path.Combine(Path.GetTempPath(), $"headless-ef-race-{Guid.NewGuid():N}.db");
        var connectionString = new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString();

        try
        {
            await using (var setup = _CreateContext(connectionString))
            {
                await setup.Database.EnsureCreatedAsync(AbortToken);
                await setup.Database.ExecuteSqlRawAsync("PRAGMA journal_mode = WAL;", AbortToken);
                setup.Items.Add(new Item { Name = "before-race" });
                await setup.SaveChangesAsync(AbortToken);
            }

            // Reader AfterExecution: the caller's SELECT reads "before-race", then the callback writes "after-race"
            // with suppressed ExecutionContext and atomic disarm so its own queries do not re-trigger.
            var ambient = new AsyncLocal<string?>();
            var readerRace = new DbCommandRaceInterceptor(DbFaultPoint.AfterExecution, "SELECT", "\"Items\"");
            string? observedAmbient = "not-invoked";
            var invocations = 0;

            readerRace.IsArmed.Should().BeFalse();
            readerRace.Arm(async ct =>
            {
                Interlocked.Increment(ref invocations);
                observedAmbient = ambient.Value;
                await using var competing = _CreateContext(connectionString, readerRace);
                competing.Items.Add(new Item { Name = "after-race" });
                await competing.SaveChangesAsync(ct);
            });
            readerRace.IsArmed.Should().BeTrue();

            ambient.Value = "outer-scope";

            await using (var db = _CreateContext(connectionString, readerRace))
            {
                _ = await db.Tags.ToListAsync(AbortToken);
                readerRace.Fired.Should().BeFalse();
                readerRace.IsArmed.Should().BeTrue();

                // Because the callback runs AFTER the SELECT executed, the reader still holds only "before-race".
                var seenByCaller = await db.Items.Select(i => i.Name).ToListAsync(AbortToken);
                seenByCaller.Should().Equal("before-race");
            }

            readerRace.Fired.Should().BeTrue();
            readerRace.IsArmed.Should().BeFalse();
            invocations.Should().Be(1);
            observedAmbient.Should().BeNull();

            await using (var verify = _CreateContext(connectionString))
            {
                var persisted = await verify.Items.OrderBy(i => i.Id).Select(i => i.Name).ToListAsync(AbortToken);
                persisted.Should().Equal("before-race", "after-race");
            }

            // NonQuery AfterExecution: the UPDATE is already visible in the DB when the callback runs.
            var nonQueryRace = new DbCommandRaceInterceptor(
                static cmd => cmd.CommandText.Contains("UPDATE", StringComparison.Ordinal),
                DbCommandKinds.NonQuery,
                DbFaultPoint.AfterExecution
            );
            string? nameSeenByCallback = null;
            nonQueryRace.Arm(async ct =>
            {
                await using var check = _CreateContext(connectionString);
                nameSeenByCallback = await check.Items.OrderBy(i => i.Id).Select(i => i.Name).FirstAsync(ct);
            });

            await using (var db = _CreateContext(connectionString, nonQueryRace))
            {
                await db.Database.ExecuteSqlRawAsync(
                    "UPDATE \"Items\" SET \"Name\" = 'updated-first' WHERE \"Name\" = 'before-race'",
                    AbortToken
                );
            }

            nonQueryRace.Fired.Should().BeTrue();
            nameSeenByCallback.Should().Be("updated-first");

            // Scalar AfterExecution: RelationalCommand.ExecuteScalarAsync invokes ScalarExecutedAsync.
            var scalarRace = new DbCommandRaceInterceptor(
                static _ => true,
                DbCommandKinds.Scalar,
                DbFaultPoint.AfterExecution
            );
            var scalarFired = false;
            scalarRace.Arm(() =>
            {
                scalarFired = true;
                return Task.CompletedTask;
            });

            await using (var scalarDb = _CreateContext(connectionString, scalarRace))
            {
                var rawSql = scalarDb.GetService<IRawSqlCommandBuilder>();
                var relationalConnection = scalarDb.GetService<IRelationalConnection>();
                var commandLogger =
                    scalarDb.GetService<Microsoft.EntityFrameworkCore.Diagnostics.IRelationalCommandDiagnosticsLogger>();
                var count = await rawSql
                    .Build("SELECT COUNT(*) FROM \"Items\";")
                    .ExecuteScalarAsync(
                        new RelationalCommandParameterObject(
                            relationalConnection,
                            parameterValues: null,
                            readerColumns: null,
                            context: scalarDb,
                            logger: commandLogger
                        ),
                        AbortToken
                    );
                count.Should().Be(2L);
            }

            scalarFired.Should().BeTrue();
            scalarRace.Fired.Should().BeTrue();
        }
        finally
        {
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                var file = dbPath + suffix;
                if (File.Exists(file))
                {
                    File.Delete(file);
                }
            }
        }
    }

    [Fact]
    public async Task should_dispose_reader_when_after_execution_race_callback_throws_and_support_per_arm_predicate()
    {
        await using var connection = await _OpenSqliteAsync();
        await using (var setup = _CreateContext(connection))
        {
            await setup.Database.EnsureCreatedAsync(AbortToken);
            setup.Items.Add(new Item { Name = "alpha" });
            setup.Tags.Add(new Tag { Label = "t1" });
            await setup.SaveChangesAsync(AbortToken);
        }

        // Shared-host pattern: one broad interceptor targeted per test via Arm(match, callback).
        var sharedRace = new DbCommandRaceInterceptor(
            static _ => true,
            DbCommandKinds.Reads,
            DbFaultPoint.AfterExecution
        );

        var tagCallbackRan = false;
        sharedRace.Arm(
            static cmd => cmd.CommandText.Contains("\"Tags\"", StringComparison.Ordinal),
            () =>
            {
                tagCallbackRan = true;
                return Task.CompletedTask;
            }
        );

        await using var db = _CreateContext(connection, sharedRace);

        // Items does not match the per-arm predicate, so the race stays armed.
        _ = await db.Items.ToListAsync(AbortToken);
        sharedRace.Fired.Should().BeFalse();
        sharedRace.IsArmed.Should().BeTrue();

        // Tags matches and fires once.
        _ = await db.Tags.ToListAsync(AbortToken);
        tagCallbackRan.Should().BeTrue();
        sharedRace.Fired.Should().BeTrue();
        sharedRace.IsArmed.Should().BeFalse();

        // When the after-execution callback throws, the open reader is disposed so the connection stays usable.
        sharedRace.Arm(
            static cmd => cmd.CommandText.Contains("\"Items\"", StringComparison.Ordinal),
            static _ => Task.FromException(new InvalidOperationException("race callback boom"))
        );

        var failingRead = () => db.Items.ToListAsync(AbortToken);
        await failingRead.Should().ThrowExactlyAsync<InvalidOperationException>().WithMessage("race callback boom");

        (await db.Items.CountAsync(AbortToken)).Should().Be(1);
    }

    [Fact]
    public async Task should_support_arm_and_disarm_on_save_changes_and_command_failure_interceptors()
    {
        await using var connection = await _OpenSqliteAsync();
        await using (var setup = _CreateContext(connection))
        {
            await setup.Database.EnsureCreatedAsync(AbortToken);
        }

        var saveFault = new SaveChangesFailureInterceptor<Item>(
            static _ => new InvalidOperationException("save boom"),
            skipMatches: 1,
            armed: false
        );
        var commandFault = new DbCommandFailureInterceptor(
            static _ => new TimeoutException("command boom"),
            static cmd => cmd.CommandText.Contains("UPDATE", StringComparison.Ordinal),
            DbCommandKinds.NonQuery,
            armed: false
        );

        saveFault.IsArmed.Should().BeFalse();
        commandFault.IsArmed.Should().BeFalse();

        await using var db = _CreateContext(connection, saveFault, commandFault);

        // Disarmed: saves and commands succeed and do not increment MatchedCount.
        db.Items.Add(new Item { Name = "unarmed" });
        await db.SaveChangesAsync(AbortToken);
        await db.Database.ExecuteSqlRawAsync("UPDATE \"Items\" SET \"Name\" = 'unarmed-2'", AbortToken);
        saveFault.MatchedCount.Should().Be(0);
        commandFault.MatchedCount.Should().Be(0);

        // Arm saveFault: 1st match skipped (skipMatches = 1), Disarm ignores intermediate save, Arm throws on 2nd match.
        saveFault.Arm();
        saveFault.IsArmed.Should().BeTrue();
        db.Items.Add(new Item { Name = "skipped" });
        await db.SaveChangesAsync(AbortToken);
        saveFault.MatchedCount.Should().Be(1);
        saveFault.FailureCount.Should().Be(0);

        saveFault.Disarm();
        saveFault.IsArmed.Should().BeFalse();
        db.Items.Add(new Item { Name = "disarmed-midway" });
        await db.SaveChangesAsync(AbortToken);
        saveFault.MatchedCount.Should().Be(1);

        saveFault.Arm();
        db.Items.Add(new Item { Name = "should-fail" });
        var saveAct = () => db.SaveChangesAsync(AbortToken);
        await saveAct.Should().ThrowExactlyAsync<InvalidOperationException>().WithMessage("save boom");
        saveFault.FailureCount.Should().Be(1);

        // Arm commandFault: next matching UPDATE fails, Disarm lets subsequent updates pass after Reset.
        commandFault.Arm();
        commandFault.IsArmed.Should().BeTrue();
        var cmdAct = () => db.Database.ExecuteSqlRawAsync("UPDATE \"Items\" SET \"Name\" = 'fail'", AbortToken);
        await cmdAct.Should().ThrowExactlyAsync<TimeoutException>().WithMessage("command boom");
        commandFault.FailureCount.Should().Be(1);

        commandFault.Reset();
        commandFault.Disarm();
        await db.Database.ExecuteSqlRawAsync("UPDATE \"Items\" SET \"Name\" = 'after-disarm'", AbortToken);
        commandFault.FailureCount.Should().Be(0);
    }

    [Fact]
    public async Task should_fail_matching_commands_respecting_skip_matches_and_max_failures()
    {
        await using var connection = await _OpenSqliteAsync();
        await using (var setup = _CreateContext(connection))
        {
            await setup.Database.EnsureCreatedAsync(AbortToken);
            setup.Items.Add(new Item { Name = "initial" });
            await setup.SaveChangesAsync(AbortToken);
        }

        // Fail once on matching UPDATE non-query.
        var failOnce = new DbCommandFailureInterceptor(
            static () => new TimeoutException("simulated transient drop"),
            "UPDATE",
            "\"Items\""
        );

        await using (var db = _CreateContext(connection, failOnce))
        {
            await db.Database.ExecuteSqlRawAsync("UPDATE \"Tags\" SET \"Label\" = 'x'", AbortToken);
            failOnce.Fired.Should().BeFalse();

            var firstAttempt = () =>
                db.Database.ExecuteSqlRawAsync("UPDATE \"Items\" SET \"Name\" = 'retried'", AbortToken);
            await firstAttempt.Should().ThrowAsync<TimeoutException>().WithMessage("*simulated transient drop*");
            failOnce.Fired.Should().BeTrue();
            failOnce.MatchedCount.Should().Be(1);
            failOnce.FailureCount.Should().Be(1);

            await db.Database.ExecuteSqlRawAsync("UPDATE \"Items\" SET \"Name\" = 'retried'", AbortToken);
            failOnce.MatchedCount.Should().Be(2);
            failOnce.FailureCount.Should().Be(1);

            // Reset allows failing again (sync path).
            failOnce.Reset();
            failOnce.Fired.Should().BeFalse();
            failOnce.MatchedCount.Should().Be(0);
            var syncAttempt = () => db.Database.ExecuteSqlRaw("UPDATE \"Items\" SET \"Name\" = 'sync'");
            syncAttempt.Should().Throw<TimeoutException>();
            failOnce.FailureCount.Should().Be(1);
        }

        // Skip first match, then fail next 2 matches on Reader kind.
        var skipOneFailTwo = new DbCommandFailureInterceptor(
            static _ => new InvalidOperationException("transient read error"),
            kinds: DbCommandKinds.Reader,
            maxFailures: 2,
            skipMatches: 1
        );

        await using (var db = _CreateContext(connection, skipOneFailTwo))
        {
            // Match 1 succeeds (skipped).
            (await db.Items.ToListAsync(AbortToken)).Should().ContainSingle();
            skipOneFailTwo.Fired.Should().BeFalse();

            // Matches 2 and 3 fail.
            var r2 = () => db.Items.ToListAsync(AbortToken);
            var r3 = () => db.Items.ToList();
            await r2.Should().ThrowAsync<InvalidOperationException>();
            r3.Should().Throw<InvalidOperationException>();
            skipOneFailTwo.FailureCount.Should().Be(2);
            skipOneFailTwo.MatchedCount.Should().Be(3);

            // Match 4 succeeds.
            (await db.Items.ToListAsync(AbortToken)).Should().ContainSingle().Which.Name.Should().Be("retried");
        }
    }

    [Fact]
    public async Task should_fail_matching_saves_sync_and_async_respecting_entity_filter_and_skip_matches()
    {
        await using var connection = await _OpenSqliteAsync();
        await using (var setup = _CreateContext(connection))
        {
            await setup.Database.EnsureCreatedAsync(AbortToken);
        }

        var interceptor = new SaveChangesFailureInterceptor<Item>(
            static _ => new InvalidOperationException("simulated save failure"),
            maxFailures: 1,
            skipMatches: 1
        );

        await using var db = _CreateContext(connection, interceptor);

        // Non-matching entity (Tag) does not advance MatchedCount or throw.
        db.Tags.Add(new Tag { Label = "t1" });
        await db.SaveChangesAsync(AbortToken);
        interceptor.MatchedCount.Should().Be(0);

        // First Item save is skipped.
        db.Items.Add(new Item { Name = "first" });
        await db.SaveChangesAsync(AbortToken);
        interceptor.MatchedCount.Should().Be(1);
        interceptor.Fired.Should().BeFalse();

        // Second Item save throws.
        db.Items.Add(new Item { Name = "second" });
        var act = () => db.SaveChangesAsync(AbortToken);
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*simulated save failure*");
        interceptor.MatchedCount.Should().Be(2);
        interceptor.FailureCount.Should().Be(1);
        interceptor.Fired.Should().BeTrue();

        // Retry succeeds.
        await db.SaveChangesAsync(AbortToken);
        interceptor.FailureCount.Should().Be(1);

        // Reset allows failing sync SaveChanges as well.
        interceptor.Reset();
        db.Items.Add(new Item { Name = "third" });
        db.SaveChanges(); // skipped match 1
        db.Items.Add(new Item { Name = "fourth" });
        var syncAct = () => db.SaveChanges();
        syncAct.Should().Throw<InvalidOperationException>();
        interceptor.FailureCount.Should().Be(1);
    }

    [Fact]
    public async Task should_fail_a_matching_command_after_the_database_executed_it()
    {
        await using var connection = await _OpenSqliteAsync();
        await using (var setup = _CreateContext(connection))
        {
            await setup.Database.EnsureCreatedAsync(AbortToken);
            setup.Items.Add(new Item { Name = "initial" });
            await setup.SaveChangesAsync(AbortToken);
        }

        var interceptor = new DbCommandFailureInterceptor(
            static _ => new TimeoutException("simulated lost reply"),
            static command => command.CommandText.Contains("\"Items\"", StringComparison.Ordinal),
            DbCommandKinds.All,
            maxFailures: 1,
            faultPoint: DbFaultPoint.AfterExecution
        );

        await using var db = _CreateContext(connection, interceptor);

        // async non-query: the write is in the transaction when the fault surfaces, and a rollback undoes it
        await using (var transaction = await db.Database.BeginTransactionAsync(AbortToken))
        {
            var update = () => db.Database.ExecuteSqlRawAsync("UPDATE \"Items\" SET \"Name\" = 'written'", AbortToken);
            await update.Should().ThrowAsync<TimeoutException>().WithMessage("*simulated lost reply*");
            interceptor.MatchedCount.Should().Be(1);
            interceptor.FailureCount.Should().Be(1);

            (await db.Items.AsNoTracking().Select(item => item.Name).SingleAsync(AbortToken)).Should().Be("written");
            await transaction.RollbackAsync(AbortToken);
        }

        (await db.Items.AsNoTracking().Select(item => item.Name).SingleAsync(AbortToken)).Should().Be("initial");

        // sync non-query: with no transaction the write is already durable
        interceptor.Reset();
        var syncUpdate = () => db.Database.ExecuteSqlRaw("UPDATE \"Items\" SET \"Name\" = 'durable'");
        syncUpdate.Should().Throw<TimeoutException>();
        db.Items.AsNoTracking().Select(item => item.Name).Single().Should().Be("durable");

        // async and sync readers: the reader is released, so the same connection serves the next command
        interceptor.Reset();
        var read = () => db.Items.AsNoTracking().ToListAsync(AbortToken);
        await read.Should().ThrowAsync<TimeoutException>();
        (await db.Items.AsNoTracking().CountAsync(AbortToken)).Should().Be(1);

        interceptor.Reset();
        var syncRead = () => db.Items.AsNoTracking().ToList();
        syncRead.Should().Throw<TimeoutException>();
        db.Items.AsNoTracking().Count().Should().Be(1);

        // async and sync scalars: EF Core issues a scalar command when it asks whether the database has tables
        var scalarFault = new DbCommandFailureInterceptor(
            static _ => new TimeoutException("simulated lost reply"),
            kinds: DbCommandKinds.Scalar,
            faultPoint: DbFaultPoint.AfterExecution
        );

        await using var scalarDb = _CreateContext(connection, scalarFault);
        var creator = scalarDb.GetService<IRelationalDatabaseCreator>();
        var scalar = () => creator.HasTablesAsync(AbortToken);
        await scalar.Should().ThrowAsync<TimeoutException>();
        (await creator.HasTablesAsync(AbortToken)).Should().BeTrue();

        scalarFault.Reset();
        var syncScalar = () => creator.HasTables();
        syncScalar.Should().Throw<TimeoutException>();
        scalarFault.FailureCount.Should().Be(1);
    }

    [Fact]
    public async Task should_fail_a_matching_save_after_its_rows_were_written()
    {
        await using var connection = await _OpenSqliteAsync();
        await using (var setup = _CreateContext(connection))
        {
            await setup.Database.EnsureCreatedAsync(AbortToken);
        }

        var interceptor = new SaveChangesFailureInterceptor<Item>(
            static _ => new InvalidOperationException("simulated failure after save"),
            faultPoint: DbFaultPoint.AfterExecution
        );

        await using var db = _CreateContext(connection, interceptor);

        // a save without the entity never matches
        db.Tags.Add(new Tag { Label = "t1" });
        await db.SaveChangesAsync(AbortToken);
        interceptor.MatchedCount.Should().Be(0);

        // async: the row is in the transaction when the fault surfaces, and a rollback undoes it
        await using (var transaction = await db.Database.BeginTransactionAsync(AbortToken))
        {
            db.Items.Add(new Item { Name = "first" });
            var save = () => db.SaveChangesAsync(AbortToken);
            await save.Should().ThrowAsync<InvalidOperationException>().WithMessage("*simulated failure after save*");
            interceptor.FailureCount.Should().Be(1);

            (await db.Items.AsNoTracking().CountAsync(AbortToken)).Should().Be(1);
            await transaction.RollbackAsync(AbortToken);
        }

        (await db.Items.AsNoTracking().CountAsync(AbortToken)).Should().Be(0);

        // the one allowed failure is spent, so the next save goes through
        db.ChangeTracker.Clear();
        db.Items.Add(new Item { Name = "second" });
        await db.SaveChangesAsync(AbortToken);
        interceptor.FailureCount.Should().Be(1);

        // sync: with no transaction the row is already durable
        interceptor.Reset();
        db.Items.Add(new Item { Name = "third" });
        var syncSave = () => db.SaveChanges();
        syncSave.Should().Throw<InvalidOperationException>();
        db.Items.AsNoTracking().Count().Should().Be(2);
    }

    [Fact]
    public async Task should_keep_race_interceptors_armed_and_unfired_when_operation_is_already_cancelled()
    {
        await using var connection = await _OpenSqliteAsync();
        await using (var setup = _CreateContext(connection))
        {
            await setup.Database.EnsureCreatedAsync(AbortToken);
        }

        using var canceledCts = new CancellationTokenSource();
        await canceledCts.CancelAsync();

        var saveRace = new SaveChangesRaceInterceptor<Item>();
        var saveCallbackCount = 0;
        saveRace.Arm(() =>
        {
            Interlocked.Increment(ref saveCallbackCount);
            return Task.CompletedTask;
        });

        await using (var db = _CreateContext(connection, saveRace))
        {
            db.Items.Add(new Item { Name = "first" });
            var canceledSave = () => db.SaveChangesAsync(canceledCts.Token);
            await canceledSave.Should().ThrowAsync<OperationCanceledException>();

            saveCallbackCount.Should().Be(0);
            saveRace.Fired.Should().BeFalse();

            // A subsequent non-cancelled save still fires the armed callback.
            await db.SaveChangesAsync(AbortToken);
            saveCallbackCount.Should().Be(1);
            saveRace.Fired.Should().BeTrue();
        }

        var commandRace = new DbCommandRaceInterceptor("SELECT", "\"Items\"");
        var commandCallbackCount = 0;
        commandRace.Arm(() =>
        {
            Interlocked.Increment(ref commandCallbackCount);
            return Task.CompletedTask;
        });

        await using (var db = _CreateContext(connection, commandRace))
        {
            var canceledRead = () => db.Items.ToListAsync(canceledCts.Token);
            await canceledRead.Should().ThrowAsync<OperationCanceledException>();

            commandCallbackCount.Should().Be(0);
            commandRace.Fired.Should().BeFalse();
            commandRace.IsArmed.Should().BeTrue();

            // A subsequent non-cancelled read still fires the armed callback.
            _ = await db.Items.ToListAsync(AbortToken);
            commandCallbackCount.Should().Be(1);
            commandRace.Fired.Should().BeTrue();
            commandRace.IsArmed.Should().BeFalse();
        }
    }

    [Fact]
    public void should_reject_invalid_interceptor_arguments()
    {
        var nullSavePredicate = () => new SaveChangesRaceInterceptor(null!);
        var nullSaveFailureFactory = () => new SaveChangesFailureInterceptor(null!);
        var nonPositiveSaveFailures = () =>
            new SaveChangesFailureInterceptor(static _ => new Exception(), maxFailures: 0);
        var negativeSaveSkip = () => new SaveChangesFailureInterceptor(static _ => new Exception(), skipMatches: -1);
        var nullCommandPredicate = () => new DbCommandRaceInterceptor((Func<System.Data.Common.DbCommand, bool>)null!);
        var emptyCommandMarkers = () => new DbCommandRaceInterceptor();
        var noneRaceKinds = () => new DbCommandRaceInterceptor(static _ => true, kinds: DbCommandKinds.None);
        var unknownRaceKinds = () => new DbCommandRaceInterceptor(static _ => true, kinds: (DbCommandKinds)99);
        var unknownRaceFaultPoint = () => new DbCommandRaceInterceptor(static _ => true, faultPoint: (DbFaultPoint)99);
        var unknownMarkerRaceFaultPoint = () => new DbCommandRaceInterceptor((DbFaultPoint)99, "SELECT");
        var race = new DbCommandRaceInterceptor(static _ => true);
        var nullArmMatch = () => race.Arm(null!, () => Task.CompletedTask);
        var nullArmCallback = () => race.Arm(static _ => true, (Func<CancellationToken, Task>)null!);
        var nullArmTaskCallback = () => race.Arm(static _ => true, (Func<Task>)null!);
        var nullFailureFactory = () =>
            new DbCommandFailureInterceptor((Func<System.Data.Common.DbCommand, Exception>)null!);
        var noneFailureKinds = () =>
            new DbCommandFailureInterceptor(static _ => new Exception(), kinds: DbCommandKinds.None);
        var unknownFailureKinds = () =>
            new DbCommandFailureInterceptor(static _ => new Exception(), kinds: (DbCommandKinds)99);
        var unknownRecorderKinds = () => new DbCommandRecorderInterceptor(matchKinds: (DbCommandKinds)99);
        var nonPositiveMaxFailures = () => new DbCommandFailureInterceptor(static _ => new Exception(), maxFailures: 0);
        var negativeSkipMatches = () => new DbCommandFailureInterceptor(static _ => new Exception(), skipMatches: -1);
        var unknownCommandFaultPoint = () =>
            new DbCommandFailureInterceptor(static _ => new Exception(), faultPoint: (DbFaultPoint)99);
        var unknownSaveFaultPoint = () =>
            new SaveChangesFailureInterceptor(static _ => new Exception(), faultPoint: (DbFaultPoint)99);

        nullSavePredicate.Should().Throw<ArgumentNullException>().WithParameterName("shouldFire");
        nullSaveFailureFactory.Should().Throw<ArgumentNullException>().WithParameterName("exceptionFactory");
        nonPositiveSaveFailures.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("maxFailures");
        negativeSaveSkip.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("skipMatches");
        nullCommandPredicate.Should().Throw<ArgumentNullException>().WithParameterName("match");
        emptyCommandMarkers.Should().Throw<ArgumentException>().WithParameterName("markers");
        noneRaceKinds.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("kinds");
        unknownRaceKinds.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("kinds");
        unknownRaceFaultPoint.Should().Throw<System.ComponentModel.InvalidEnumArgumentException>();
        unknownMarkerRaceFaultPoint.Should().Throw<System.ComponentModel.InvalidEnumArgumentException>();
        nullArmMatch.Should().Throw<ArgumentNullException>().WithParameterName("match");
        nullArmCallback.Should().Throw<ArgumentNullException>().WithParameterName("callback");
        nullArmTaskCallback.Should().Throw<ArgumentNullException>().WithParameterName("callback");
        nullFailureFactory.Should().Throw<ArgumentNullException>().WithParameterName("exceptionFactory");
        noneFailureKinds.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("kinds");
        unknownFailureKinds.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("kinds");
        unknownRecorderKinds.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("matchKinds");
        nonPositiveMaxFailures.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("maxFailures");
        negativeSkipMatches.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("skipMatches");
        unknownCommandFaultPoint.Should().Throw<System.ComponentModel.InvalidEnumArgumentException>();
        unknownSaveFaultPoint.Should().Throw<System.ComponentModel.InvalidEnumArgumentException>();
    }

    private static async Task<SqliteConnection> _OpenSqliteAsync()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(AbortToken);

        return connection;
    }

    private static TestDbContext _CreateContext(
        SqliteConnection connection,
        params Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor[] interceptors
    )
    {
        var options = new DbContextOptionsBuilder<TestDbContext>()
            .UseSqlite(connection)
            .AddInterceptors(interceptors)
            .Options;

        return new TestDbContext(options);
    }

    private static TestDbContext _CreateContext(
        string connectionString,
        params Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor[] interceptors
    )
    {
        var options = new DbContextOptionsBuilder<TestDbContext>()
            .UseSqlite(connectionString)
            .AddInterceptors(interceptors)
            .Options;

        return new TestDbContext(options);
    }

    private sealed class TestDbContext(DbContextOptions<TestDbContext> options) : DbContext(options)
    {
        public DbSet<Item> Items => Set<Item>();

        public DbSet<Tag> Tags => Set<Tag>();
    }

    private sealed class Item
    {
        public int Id { get; set; }

        public string Name { get; set; } = string.Empty;
    }

    private sealed class Tag
    {
        public int Id { get; set; }

        public string Label { get; set; } = string.Empty;
    }
}
