// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Linq.Expressions;
using Headless.EntityFramework;
using Headless.EntityFramework.Testing;
using Headless.Testing.Tests;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Tests;

public sealed class CountPerMonthExtensionsTests : TestBase
{
    [Fact]
    public async Task should_group_counts_in_database_when_date_only_count_per_month()
    {
        // given
        await using var fixture = await MonthCountFixture.CreateAsync(AbortToken);
        fixture.CommandLog.Clear();

        // when
        var buckets = (
            await fixture.Context.Rows.CountPerMonthAsync(
                static row => row.DateOnlyValue,
                new DateOnly(2026, 1, 15),
                new DateOnly(2026, 4, 20),
                AbortToken
            )
        ).ToArray();

        // then
        buckets
            .Should()
            .Equal(
                new EntityPerDateOnly(new DateOnly(2026, 2, 1), 2),
                new EntityPerDateOnly(new DateOnly(2026, 3, 1), 1),
                new EntityPerDateOnly(new DateOnly(2026, 4, 1), 0)
            );
        fixture.CommandLog.Statements.Any(_IsGroupedCountSql).Should().BeTrue();
    }

    [Fact]
    public async Task should_reject_an_inverted_date_time_offset_range_before_query_execution()
    {
        await using var fixture = await MonthCountFixture.CreateAsync(AbortToken);
        fixture.CommandLog.Clear();
        var offset = TimeSpan.FromHours(2);

        Func<Task> action = async () =>
            await fixture.Context.Rows.CountPerMonthAsync(
                static row => row.DateTimeOffsetValue,
                new DateTimeOffset(2026, 4, 20, 0, 0, 0, offset),
                new DateTimeOffset(2026, 1, 15, 0, 0, 0, offset),
                AbortToken
            );

        await action.Should().ThrowAsync<ArgumentException>().WithParameterName("start");
        fixture.CommandLog.Statements.Should().BeEmpty();
    }

    [Fact]
    public async Task should_compile_date_only_count_per_month_once_for_any_dates()
    {
        // given
        await using var fixture = await MonthCountFixture.CreateAsync(AbortToken);
        await _CompilationsAsync(fixture, _ => new DateOnly(2026, 1, 15));
        var sameDates = await _CompilationsAsync(fixture, _ => new DateOnly(2026, 1, 15));

        // when
        var distinctDates = await _CompilationsAsync(fixture, call => new DateOnly(2025, 1 + call, 15));

        // then: the dates are query parameters, so new dates reuse the compiled query
        distinctDates.Should().Be(sameDates);
    }

    [Fact]
    public async Task should_compile_date_time_offset_count_per_month_once_for_any_dates()
    {
        // given
        await using var fixture = await MonthCountFixture.CreateAsync(AbortToken);
        var offset = TimeSpan.FromHours(2);
        await _CompilationsAsync(fixture, _ => new DateTimeOffset(2026, 1, 15, 0, 0, 0, offset));
        var sameDates = await _CompilationsAsync(fixture, _ => new DateTimeOffset(2026, 1, 15, 0, 0, 0, offset));

        // when
        var distinctDates = await _CompilationsAsync(fixture, call => new DateTimeOffset(
            2025,
            1 + call,
            15,
            0,
            0,
            0,
            offset
        ));

        // then
        distinctDates.Should().Be(sameDates);
    }

    [Fact]
    public async Task should_count_per_month_when_selecting_nested_properties()
    {
        await using var fixture = await MonthCountFixture.CreateAsync(AbortToken);

        var dateOnlyBuckets = (
            await fixture.Context.Rows.CountPerMonthAsync(
                static row => row.Period.StartDate,
                new DateOnly(2026, 1, 15),
                new DateOnly(2026, 4, 20),
                AbortToken
            )
        ).ToArray();

        dateOnlyBuckets
            .Should()
            .Equal(
                new EntityPerDateOnly(new DateOnly(2026, 2, 1), 2),
                new EntityPerDateOnly(new DateOnly(2026, 3, 1), 1),
                new EntityPerDateOnly(new DateOnly(2026, 4, 1), 0)
            );

        var offset = TimeSpan.FromHours(2);
        var offsetBuckets = (
            await fixture.Context.Rows.CountPerMonthAsync(
                static row => row.Period.CreatedAt,
                new DateTimeOffset(2026, 1, 15, 0, 0, 0, offset),
                new DateTimeOffset(2026, 4, 20, 0, 0, 0, offset),
                AbortToken
            )
        ).ToArray();

        offsetBuckets
            .Should()
            .Equal(
                new EntityPerDateTimeOffset(new DateTimeOffset(2026, 2, 1, 0, 0, 0, offset), 2),
                new EntityPerDateTimeOffset(new DateTimeOffset(2026, 3, 1, 0, 0, 0, offset), 1),
                new EntityPerDateTimeOffset(new DateTimeOffset(2026, 4, 1, 0, 0, 0, offset), 0)
            );
    }

    [Fact]
    public async Task should_reject_null_property_selector_when_counting_per_month()
    {
        await using var fixture = await MonthCountFixture.CreateAsync(AbortToken);

        Func<Task> dateOnlyAction = async () =>
            await fixture.Context.Rows.CountPerMonthAsync(
                (Expression<Func<MonthCountRow, DateOnly>>)null!,
                new DateOnly(2026, 1, 1),
                new DateOnly(2026, 2, 1),
                AbortToken
            );

        Func<Task> offsetAction = async () =>
            await fixture.Context.Rows.CountPerMonthAsync(
                (Expression<Func<MonthCountRow, DateTimeOffset>>)null!,
                new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
                new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero),
                AbortToken
            );

        await dateOnlyAction.Should().ThrowAsync<ArgumentNullException>().WithParameterName("propSelector");
        await offsetAction.Should().ThrowAsync<ArgumentNullException>().WithParameterName("propSelector");
    }

    [Fact]
    public async Task should_count_per_month_at_min_and_max_date_only_boundaries()
    {
        await using var fixture = await MonthCountFixture.CreateAsync(AbortToken);
        await fixture.Context.Rows.AddRangeAsync(
            [
                new MonthCountRow
                {
                    DateOnlyValue = new DateOnly(0001, 2, 10),
                    DateTimeOffsetValue = new DateTimeOffset(0001, 2, 10, 0, 0, 0, TimeSpan.Zero),
                    Period = new DatePeriod
                    {
                        StartDate = new DateOnly(0001, 2, 10),
                        CreatedAt = new DateTimeOffset(0001, 2, 10, 0, 0, 0, TimeSpan.Zero),
                    },
                },
                new MonthCountRow
                {
                    DateOnlyValue = new DateOnly(9999, 12, 15),
                    DateTimeOffsetValue = new DateTimeOffset(9999, 12, 15, 0, 0, 0, TimeSpan.Zero),
                    Period = new DatePeriod
                    {
                        StartDate = new DateOnly(9999, 12, 15),
                        CreatedAt = new DateTimeOffset(9999, 12, 15, 0, 0, 0, TimeSpan.Zero),
                    },
                },
            ],
            AbortToken
        );
        await fixture.Context.SaveChangesAsync(AbortToken);

        var minBuckets = (
            await fixture.Context.Rows.CountPerMonthAsync(
                static row => row.DateOnlyValue,
                DateOnly.MinValue,
                new DateOnly(0001, 3, 15),
                AbortToken
            )
        ).ToArray();

        minBuckets
            .Should()
            .Equal(
                new EntityPerDateOnly(new DateOnly(0001, 2, 1), 1),
                new EntityPerDateOnly(new DateOnly(0001, 3, 1), 0)
            );

        var maxBuckets = (
            await fixture.Context.Rows.CountPerMonthAsync(
                static row => row.DateOnlyValue,
                new DateOnly(9999, 10, 15),
                DateOnly.MaxValue,
                AbortToken
            )
        ).ToArray();

        maxBuckets
            .Should()
            .Equal(
                new EntityPerDateOnly(new DateOnly(9999, 11, 1), 0),
                new EntityPerDateOnly(new DateOnly(9999, 12, 1), 1)
            );

        var emptyMin = await fixture.Context.Rows.CountPerMonthAsync(
            static row => row.DateOnlyValue,
            DateOnly.MinValue,
            DateOnly.MinValue,
            AbortToken
        );
        var emptyMax = await fixture.Context.Rows.CountPerMonthAsync(
            static row => row.DateOnlyValue,
            DateOnly.MaxValue,
            DateOnly.MaxValue,
            AbortToken
        );

        emptyMin.Should().BeEmpty();
        emptyMax.Should().BeEmpty();
    }

    [Fact]
    public async Task should_count_per_month_at_min_and_max_date_time_offset_boundaries()
    {
        await using var fixture = await MonthCountFixture.CreateAsync(AbortToken);
        await fixture.Context.Rows.AddRangeAsync(
            [
                new MonthCountRow
                {
                    DateOnlyValue = new DateOnly(0001, 2, 10),
                    DateTimeOffsetValue = new DateTimeOffset(0001, 2, 10, 0, 0, 0, TimeSpan.Zero),
                    Period = new DatePeriod
                    {
                        StartDate = new DateOnly(0001, 2, 10),
                        CreatedAt = new DateTimeOffset(0001, 2, 10, 0, 0, 0, TimeSpan.Zero),
                    },
                },
                new MonthCountRow
                {
                    DateOnlyValue = new DateOnly(9999, 12, 15),
                    DateTimeOffsetValue = new DateTimeOffset(9999, 12, 15, 0, 0, 0, TimeSpan.Zero),
                    Period = new DatePeriod
                    {
                        StartDate = new DateOnly(9999, 12, 15),
                        CreatedAt = new DateTimeOffset(9999, 12, 15, 0, 0, 0, TimeSpan.Zero),
                    },
                },
            ],
            AbortToken
        );
        await fixture.Context.SaveChangesAsync(AbortToken);

        var minBuckets = (
            await fixture.Context.Rows.CountPerMonthAsync(
                static row => row.DateTimeOffsetValue,
                DateTimeOffset.MinValue,
                new DateTimeOffset(0001, 3, 15, 0, 0, 0, TimeSpan.Zero),
                AbortToken
            )
        ).ToArray();

        minBuckets
            .Should()
            .Equal(
                new EntityPerDateTimeOffset(new DateTimeOffset(0001, 2, 1, 0, 0, 0, TimeSpan.Zero), 1),
                new EntityPerDateTimeOffset(new DateTimeOffset(0001, 3, 1, 0, 0, 0, TimeSpan.Zero), 0)
            );

        var offset = TimeSpan.FromHours(2);
        var minPositiveOffsetBuckets = (
            await fixture.Context.Rows.CountPerMonthAsync(
                static row => row.DateTimeOffsetValue,
                new DateTimeOffset(0001, 1, 1, 5, 0, 0, offset),
                new DateTimeOffset(0001, 3, 15, 0, 0, 0, offset),
                AbortToken
            )
        ).ToArray();

        minPositiveOffsetBuckets
            .Should()
            .Equal(
                new EntityPerDateTimeOffset(new DateTimeOffset(0001, 2, 1, 0, 0, 0, offset), 1),
                new EntityPerDateTimeOffset(new DateTimeOffset(0001, 3, 1, 0, 0, 0, offset), 0)
            );

        var maxBuckets = (
            await fixture.Context.Rows.CountPerMonthAsync(
                static row => row.DateTimeOffsetValue,
                new DateTimeOffset(9999, 10, 15, 0, 0, 0, TimeSpan.Zero),
                DateTimeOffset.MaxValue,
                AbortToken
            )
        ).ToArray();

        maxBuckets
            .Should()
            .Equal(
                new EntityPerDateTimeOffset(new DateTimeOffset(9999, 11, 1, 0, 0, 0, TimeSpan.Zero), 0),
                new EntityPerDateTimeOffset(new DateTimeOffset(9999, 12, 1, 0, 0, 0, TimeSpan.Zero), 1)
            );

        var maxPositiveOffsetBuckets = (
            await fixture.Context.Rows.CountPerMonthAsync(
                static row => row.DateTimeOffsetValue,
                new DateTimeOffset(9999, 10, 15, 0, 0, 0, offset),
                DateTimeOffset.MaxValue,
                AbortToken
            )
        ).ToArray();

        maxPositiveOffsetBuckets
            .Should()
            .Equal(
                new EntityPerDateTimeOffset(new DateTimeOffset(9999, 11, 1, 0, 0, 0, offset), 0),
                new EntityPerDateTimeOffset(new DateTimeOffset(9999, 12, 1, 0, 0, 0, offset), 1)
            );
    }

    [Fact]
    public async Task should_bucket_date_time_offset_rows_in_start_offset_across_month_boundaries()
    {
        await using var fixture = await MonthCountFixture.CreateAsync(AbortToken);
        fixture.Context.Rows.RemoveRange(fixture.Context.Rows);
        await fixture.Context.SaveChangesAsync(AbortToken);

        await fixture.Context.Rows.AddRangeAsync(
            [
                // 2026-02-01T01:00:00+02:00 (Feb in +02:00, Jan in UTC and -05:00)
                new MonthCountRow
                {
                    DateOnlyValue = new DateOnly(2026, 2, 1),
                    DateTimeOffsetValue = new DateTimeOffset(2026, 1, 31, 23, 0, 0, TimeSpan.Zero),
                    Period = new DatePeriod
                    {
                        StartDate = new DateOnly(2026, 2, 1),
                        CreatedAt = new DateTimeOffset(2026, 1, 31, 23, 0, 0, TimeSpan.Zero),
                    },
                },
                // 2026-02-28T23:00:00+02:00 (Feb in +02:00, Mar in stored +05:00)
                new MonthCountRow
                {
                    DateOnlyValue = new DateOnly(2026, 2, 28),
                    DateTimeOffsetValue = new DateTimeOffset(2026, 3, 1, 2, 0, 0, TimeSpan.FromHours(5)),
                    Period = new DatePeriod
                    {
                        StartDate = new DateOnly(2026, 2, 28),
                        CreatedAt = new DateTimeOffset(2026, 3, 1, 2, 0, 0, TimeSpan.FromHours(5)),
                    },
                },
                // 2026-03-01T01:00:00+02:00 (Mar in +02:00, Feb in UTC and -05:00)
                new MonthCountRow
                {
                    DateOnlyValue = new DateOnly(2026, 3, 1),
                    DateTimeOffsetValue = new DateTimeOffset(2026, 2, 28, 23, 0, 0, TimeSpan.Zero),
                    Period = new DatePeriod
                    {
                        StartDate = new DateOnly(2026, 3, 1),
                        CreatedAt = new DateTimeOffset(2026, 2, 28, 23, 0, 0, TimeSpan.Zero),
                    },
                },
                // 2026-03-31T21:00:00-05:00 (Mar in -05:00, Apr in UTC and +02:00)
                new MonthCountRow
                {
                    DateOnlyValue = new DateOnly(2026, 4, 1),
                    DateTimeOffsetValue = new DateTimeOffset(2026, 4, 1, 2, 0, 0, TimeSpan.Zero),
                    Period = new DatePeriod
                    {
                        StartDate = new DateOnly(2026, 4, 1),
                        CreatedAt = new DateTimeOffset(2026, 4, 1, 2, 0, 0, TimeSpan.Zero),
                    },
                },
            ],
            AbortToken
        );
        await fixture.Context.SaveChangesAsync(AbortToken);

        var plusTwo = TimeSpan.FromHours(2);
        var plusTwoBuckets = (
            await fixture.Context.Rows.CountPerMonthAsync(
                static row => row.DateTimeOffsetValue,
                new DateTimeOffset(2026, 1, 15, 0, 0, 0, plusTwo),
                new DateTimeOffset(2026, 3, 15, 0, 0, 0, plusTwo),
                AbortToken
            )
        ).ToArray();

        plusTwoBuckets
            .Should()
            .Equal(
                new EntityPerDateTimeOffset(new DateTimeOffset(2026, 2, 1, 0, 0, 0, plusTwo), 2),
                new EntityPerDateTimeOffset(new DateTimeOffset(2026, 3, 1, 0, 0, 0, plusTwo), 1)
            );

        var minusFive = TimeSpan.FromHours(-5);
        var minusFiveBuckets = (
            await fixture.Context.Rows.CountPerMonthAsync(
                static row => row.DateTimeOffsetValue,
                new DateTimeOffset(2026, 1, 15, 0, 0, 0, minusFive),
                new DateTimeOffset(2026, 3, 15, 0, 0, 0, minusFive),
                AbortToken
            )
        ).ToArray();

        minusFiveBuckets
            .Should()
            .Equal(
                new EntityPerDateTimeOffset(new DateTimeOffset(2026, 2, 1, 0, 0, 0, minusFive), 2),
                new EntityPerDateTimeOffset(new DateTimeOffset(2026, 3, 1, 0, 0, 0, minusFive), 1)
            );
    }

    [Fact]
    public async Task should_clamp_rows_near_max_value_with_positive_start_offset_without_overflow()
    {
        var rows = new TestAsyncEnumerable<MonthCountRow>([
            new MonthCountRow
            {
                DateOnlyValue = new DateOnly(9999, 11, 30),
                DateTimeOffsetValue = new DateTimeOffset(9999, 11, 30, 21, 0, 0, TimeSpan.Zero),
                Period = new DatePeriod(),
            },
            new MonthCountRow
            {
                DateOnlyValue = new DateOnly(9999, 11, 30),
                DateTimeOffsetValue = new DateTimeOffset(9999, 11, 30, 23, 0, 0, TimeSpan.Zero),
                Period = new DatePeriod(),
            },
            new MonthCountRow
            {
                DateOnlyValue = new DateOnly(9999, 12, 1),
                DateTimeOffsetValue = new DateTimeOffset(9999, 12, 1, 1, 0, 0, TimeSpan.Zero),
                Period = new DatePeriod(),
            },
            new MonthCountRow
            {
                DateOnlyValue = new DateOnly(9999, 12, 31),
                DateTimeOffsetValue = new DateTimeOffset(9999, 12, 31, 23, 30, 0, TimeSpan.Zero),
                Period = new DatePeriod(),
            },
            new MonthCountRow
            {
                DateOnlyValue = new DateOnly(9999, 12, 31),
                DateTimeOffsetValue = DateTimeOffset.MaxValue,
                Period = new DatePeriod(),
            },
        ]);

        var plusTwo = TimeSpan.FromHours(2);
        var plusTwoBuckets = (
            await rows.CountPerMonthAsync(
                static row => row.DateTimeOffsetValue,
                new DateTimeOffset(9999, 10, 15, 0, 0, 0, plusTwo),
                DateTimeOffset.MaxValue,
                AbortToken
            )
        ).ToArray();

        plusTwoBuckets
            .Should()
            .Equal(
                new EntityPerDateTimeOffset(new DateTimeOffset(9999, 11, 1, 0, 0, 0, plusTwo), 1),
                new EntityPerDateTimeOffset(new DateTimeOffset(9999, 12, 1, 0, 0, 0, plusTwo), 4)
            );

        // Negative offsets move backward, so 9999-12-01T01:00Z must stay in November (-05:00) and not clamp.
        var minusFive = TimeSpan.FromHours(-5);
        var minusFiveBuckets = (
            await rows.CountPerMonthAsync(
                static row => row.DateTimeOffsetValue,
                new DateTimeOffset(9999, 10, 15, 0, 0, 0, minusFive),
                DateTimeOffset.MaxValue,
                AbortToken
            )
        ).ToArray();

        minusFiveBuckets
            .Should()
            .Equal(
                new EntityPerDateTimeOffset(new DateTimeOffset(9999, 11, 1, 0, 0, 0, minusFive), 3),
                new EntityPerDateTimeOffset(new DateTimeOffset(9999, 12, 1, 0, 0, 0, minusFive), 2)
            );
    }

    private static async Task<int> _CompilationsAsync(MonthCountFixture fixture, Func<int, DateOnly> start)
    {
        fixture.Compilations = 0;

        for (var call = 0; call < 3; call++)
        {
            var from = start(call);
            _ = await fixture.Context.Rows.CountPerMonthAsync(
                static row => row.DateOnlyValue,
                from,
                from.AddMonths(4),
                AbortToken
            );
        }

        return fixture.Compilations;
    }

    private static async Task<int> _CompilationsAsync(MonthCountFixture fixture, Func<int, DateTimeOffset> start)
    {
        fixture.Compilations = 0;

        for (var call = 0; call < 3; call++)
        {
            var from = start(call);
            _ = await fixture.Context.Rows.CountPerMonthAsync(
                static row => row.DateTimeOffsetValue,
                from,
                from.AddMonths(4),
                AbortToken
            );
        }

        return fixture.Compilations;
    }

    private static bool _IsGroupedCountSql(string sql)
    {
        return sql.Contains("GROUP BY", StringComparison.OrdinalIgnoreCase)
            && sql.Contains("COUNT", StringComparison.OrdinalIgnoreCase);
    }

    private sealed class MonthCountFixture : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        private readonly CompilationCounter _compilations;

        private MonthCountFixture(
            SqliteConnection connection,
            MonthCountDbContext context,
            DbCommandRecorderInterceptor commandLog,
            CompilationCounter compilations
        )
        {
            _connection = connection;
            _compilations = compilations;
            Context = context;
            CommandLog = commandLog;
        }

        public MonthCountDbContext Context { get; }

        public DbCommandRecorderInterceptor CommandLog { get; }

        public int Compilations
        {
            get => _compilations.Count;
            set => _compilations.Count = value;
        }

        public static async Task<MonthCountFixture> CreateAsync(CancellationToken cancellationToken)
        {
            var connection = new SqliteConnection("DataSource=:memory:");
            await connection.OpenAsync(cancellationToken);

            var commandLog = new DbCommandRecorderInterceptor(matchKinds: DbCommandKinds.Reader);
            var compilations = new CompilationCounter();
            var options = new DbContextOptionsBuilder<MonthCountDbContext>()
                .UseSqlite(connection)
                .AddInterceptors(commandLog)
                .LogTo(
                    _ => compilations.Count++,
                    (id, _) => id == CoreEventId.QueryCompilationStarting,
                    DbContextLoggerOptions.None
                )
                .Options;
            var context = new MonthCountDbContext(options);

            try
            {
                await context.Database.EnsureCreatedAsync(cancellationToken);

                await context.Rows.AddRangeAsync(
                    [
                        new MonthCountRow
                        {
                            DateOnlyValue = new DateOnly(2026, 2, 2),
                            DateTimeOffsetValue = new DateTimeOffset(2026, 2, 2, 0, 0, 0, TimeSpan.FromHours(2)),
                            Period = new DatePeriod
                            {
                                StartDate = new DateOnly(2026, 2, 2),
                                CreatedAt = new DateTimeOffset(2026, 2, 2, 0, 0, 0, TimeSpan.FromHours(2)),
                            },
                        },
                        new MonthCountRow
                        {
                            DateOnlyValue = new DateOnly(2026, 2, 20),
                            DateTimeOffsetValue = new DateTimeOffset(2026, 2, 20, 0, 0, 0, TimeSpan.FromHours(2)),
                            Period = new DatePeriod
                            {
                                StartDate = new DateOnly(2026, 2, 20),
                                CreatedAt = new DateTimeOffset(2026, 2, 20, 0, 0, 0, TimeSpan.FromHours(2)),
                            },
                        },
                        new MonthCountRow
                        {
                            DateOnlyValue = new DateOnly(2026, 3, 5),
                            DateTimeOffsetValue = new DateTimeOffset(2026, 3, 5, 0, 0, 0, TimeSpan.FromHours(2)),
                            Period = new DatePeriod
                            {
                                StartDate = new DateOnly(2026, 3, 5),
                                CreatedAt = new DateTimeOffset(2026, 3, 5, 0, 0, 0, TimeSpan.FromHours(2)),
                            },
                        },
                        new MonthCountRow
                        {
                            DateOnlyValue = new DateOnly(2026, 5, 1),
                            DateTimeOffsetValue = new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.FromHours(2)),
                            Period = new DatePeriod
                            {
                                StartDate = new DateOnly(2026, 5, 1),
                                CreatedAt = new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.FromHours(2)),
                            },
                        },
                    ],
                    cancellationToken
                );

                await context.SaveChangesAsync(cancellationToken);

                return new(connection, context, commandLog, compilations);
            }
            catch
            {
                await context.DisposeAsync();
                await connection.DisposeAsync();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Context.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }

    private sealed class MonthCountDbContext(DbContextOptions<MonthCountDbContext> options) : DbContext(options)
    {
        public DbSet<MonthCountRow> Rows => Set<MonthCountRow>();

        // SQLite cannot compare DateTimeOffset columns; storing UTC ticks in the high bits keeps range predicates
        // comparing instants (matching PostgreSQL/SQL Server) while preserving each row's stored offset.
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var entity = modelBuilder.Entity<MonthCountRow>();
            entity.Property(x => x.DateTimeOffsetValue).HasConversion(new UtcOrderedDateTimeOffsetConverter());
            entity.ComplexProperty(
                x => x.Period,
                period =>
                {
                    period.Property(x => x.CreatedAt).HasConversion(new UtcOrderedDateTimeOffsetConverter());
                }
            );
        }
    }

    private sealed class UtcOrderedDateTimeOffsetConverter()
        : ValueConverter<DateTimeOffset, long>(
            v => ((v.UtcTicks / 1000) << 11) | ((long)v.Offset.TotalMinutes & 0x7FF),
            v =>
                new DateTimeOffset(new DateTime((v >> 11) * 1000, DateTimeKind.Utc)).ToOffset(
                    TimeSpan.FromMinutes((int)(v << 53 >> 53))
                )
        );

    private sealed class MonthCountRow
    {
        public int Id { get; set; }

        public DateOnly DateOnlyValue { get; init; }

        public DateTimeOffset DateTimeOffsetValue { get; init; }

        public required DatePeriod Period { get; init; }
    }

    private sealed class DatePeriod
    {
        public DateOnly StartDate { get; init; }

        public DateTimeOffset CreatedAt { get; init; }
    }

    private sealed class CompilationCounter
    {
        public int Count { get; set; }
    }

    private sealed class TestAsyncEnumerable<T> : EnumerableQuery<T>, IAsyncEnumerable<T>, IQueryable<T>
    {
        public TestAsyncEnumerable(IEnumerable<T> enumerable)
            : base(enumerable) { }

        public TestAsyncEnumerable(Expression expression)
            : base(expression) { }

        IQueryProvider IQueryable.Provider => new TestAsyncQueryProvider<T>(this);

        public IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default) =>
            new TestAsyncEnumerator<T>(this.AsEnumerable().GetEnumerator());
    }

    private sealed class TestAsyncQueryProvider<TEntity>(IQueryProvider inner) : IAsyncQueryProvider
    {
        public IQueryable CreateQuery(Expression expression) => new TestAsyncEnumerable<TEntity>(expression);

        public IQueryable<TElement> CreateQuery<TElement>(Expression expression) =>
            new TestAsyncEnumerable<TElement>(expression);

        public object? Execute(Expression expression) => inner.Execute(expression);

        public TResult Execute<TResult>(Expression expression) => inner.Execute<TResult>(expression);

        public TResult ExecuteAsync<TResult>(Expression expression, CancellationToken cancellationToken = default) =>
            Execute<TResult>(expression);
    }

    private sealed class TestAsyncEnumerator<T>(IEnumerator<T> inner) : IAsyncEnumerator<T>
    {
        public T Current => inner.Current;

        public ValueTask DisposeAsync()
        {
            inner.Dispose();
            return ValueTask.CompletedTask;
        }

        public ValueTask<bool> MoveNextAsync() => ValueTask.FromResult(inner.MoveNext());
    }
}
