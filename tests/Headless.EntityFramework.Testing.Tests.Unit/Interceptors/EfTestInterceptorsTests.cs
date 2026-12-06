// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.EntityFramework.Testing;
using Headless.Testing.Tests;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Tests.Interceptors;

public sealed class EfTestInterceptorsTests : TestBase
{
    [Fact]
    public async Task should_count_all_and_matching_commands_and_reset_counts()
    {
        await using var connection = await _OpenSqliteAsync();
        var counter = new DbCommandCounterInterceptor("SELECT", "\"Items\"");

        await using (var db = _CreateContext(connection, counter))
        {
            await db.Database.EnsureCreatedAsync(AbortToken);
            counter.Reset();

            db.Items.Add(new Item { Name = "alpha" });
            await db.SaveChangesAsync(AbortToken); // Reader or NonQuery insert
            var list = await db.Items.ToListAsync(AbortToken);
            var count = await db.Items.CountAsync(AbortToken);
            _ = db.Items.ToList(); // sync reader
            _ = db.Database.ExecuteSqlRaw("UPDATE \"Items\" SET \"Name\" = 'beta'"); // sync non-query
            await db.Database.ExecuteSqlRawAsync("UPDATE \"Items\" SET \"Name\" = 'gamma'", AbortToken); // async non-query
            _ = db.Items.Count(); // sync reader/scalar

            list.Should().ContainSingle();
            count.Should().Be(1);
        }

        // 1 insert + 2 ToList + 2 Count + 2 UPDATEs = 7 commands; 4 SELECT reads on "Items"
        counter.All.Should().BeGreaterThanOrEqualTo(7);
        counter.Matching.Should().BeGreaterThanOrEqualTo(4);

        counter.Reset();
        counter.All.Should().Be(0);
        counter.Matching.Should().Be(0);
    }

    [Fact]
    public async Task should_count_commands_by_custom_predicate_and_command_kinds()
    {
        await using var connection = await _OpenSqliteAsync();
        var nonQueryCounter = new DbCommandCounterInterceptor(
            static cmd => cmd.CommandText.Contains("UPDATE", StringComparison.Ordinal),
            DbCommandKinds.NonQuery
        );

        await using (var db = _CreateContext(connection, nonQueryCounter))
        {
            await db.Database.EnsureCreatedAsync(AbortToken);
            nonQueryCounter.Reset();

            db.Items.Add(new Item { Name = "alpha" });
            await db.SaveChangesAsync(AbortToken);
            await db.Database.ExecuteSqlRawAsync("UPDATE \"Items\" SET \"Name\" = 'beta'", AbortToken);
            _ = await db.Items.ToListAsync(AbortToken);
        }

        nonQueryCounter.Matching.Should().Be(1);
        nonQueryCounter.All.Should().BeGreaterThanOrEqualTo(3);

        // Empty markers constructor matches every read command.
        var allReads = new DbCommandCounterInterceptor();
        await using (var db = _CreateContext(connection, allReads))
        {
            _ = await db.Items.ToListAsync(AbortToken);
            await db.Database.ExecuteSqlRawAsync("UPDATE \"Items\" SET \"Name\" = 'gamma'", AbortToken);
        }

        allReads.Matching.Should().Be(1);
        allReads.All.Should().Be(2);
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
    public async Task should_fail_first_n_matching_commands_and_allow_retries_to_succeed()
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
            // Non-matching UPDATE on Tags succeeds without tripping the interceptor.
            await db.Database.ExecuteSqlRawAsync("UPDATE \"Tags\" SET \"Label\" = 'x'", AbortToken);
            failOnce.Fired.Should().BeFalse();

            // First matching UPDATE throws.
            var firstAttempt = () =>
                db.Database.ExecuteSqlRawAsync("UPDATE \"Items\" SET \"Name\" = 'retried'", AbortToken);
            await firstAttempt.Should().ThrowAsync<TimeoutException>().WithMessage("*simulated transient drop*");
            failOnce.Fired.Should().BeTrue();
            failOnce.FailureCount.Should().Be(1);

            // Second attempt (retry) succeeds.
            await db.Database.ExecuteSqlRawAsync("UPDATE \"Items\" SET \"Name\" = 'retried'", AbortToken);
            failOnce.FailureCount.Should().Be(1);

            // Reset allows failing again (sync path).
            failOnce.Reset();
            failOnce.Fired.Should().BeFalse();
            var syncAttempt = () => db.Database.ExecuteSqlRaw("UPDATE \"Items\" SET \"Name\" = 'sync'");
            syncAttempt.Should().Throw<TimeoutException>();
            failOnce.FailureCount.Should().Be(1);
        }

        // Multi-failure + Reader kind.
        var failTwiceOnRead = new DbCommandFailureInterceptor(
            static _ => new InvalidOperationException("transient read error"),
            kinds: DbCommandKinds.Reader,
            maxFailures: 2
        );

        await using (var db = _CreateContext(connection, failTwiceOnRead))
        {
            var r1 = () => db.Items.ToListAsync(AbortToken);
            var r2 = () => db.Items.ToList();
            await r1.Should().ThrowAsync<InvalidOperationException>();
            r2.Should().Throw<InvalidOperationException>();
            failTwiceOnRead.FailureCount.Should().Be(2);

            var rows = await db.Items.ToListAsync(AbortToken);
            rows.Should().ContainSingle().Which.Name.Should().Be("retried");
        }
    }

    [Fact]
    public void should_reject_invalid_interceptor_arguments()
    {
        var nullSavePredicate = () => new SaveChangesRaceInterceptor(null!);
        var nullCommandPredicate = () => new DbCommandRaceInterceptor((Func<System.Data.Common.DbCommand, bool>)null!);
        var emptyCommandMarkers = () => new DbCommandRaceInterceptor();
        var nullFailureFactory = () =>
            new DbCommandFailureInterceptor((Func<System.Data.Common.DbCommand, Exception>)null!);
        var nonPositiveMaxFailures = () => new DbCommandFailureInterceptor(static _ => new Exception(), maxFailures: 0);

        nullSavePredicate.Should().Throw<ArgumentNullException>().WithParameterName("shouldFire");
        nullCommandPredicate.Should().Throw<ArgumentNullException>().WithParameterName("match");
        emptyCommandMarkers.Should().Throw<ArgumentException>().WithParameterName("markers");
        nullFailureFactory.Should().Throw<ArgumentNullException>().WithParameterName("exceptionFactory");
        nonPositiveMaxFailures.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("maxFailures");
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
