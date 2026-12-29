// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Tests;

public sealed class CountPerMonthSqlTests : TestBase
{
    [Fact]
    public async Task should_translate_offset_shifted_month_grouping_on_postgresql_and_sql_server()
    {
        var start = new DateTimeOffset(2026, 1, 15, 0, 0, 0, TimeSpan.FromHours(2));
        var end = new DateTimeOffset(2026, 3, 15, 0, 0, 0, TimeSpan.FromHours(2));

        var pgSql = await _CaptureSqlAsync(
            builder => builder.UseNpgsql("Host=localhost;Database=unused"),
            start,
            end,
            AbortToken
        );

        var sqlServerSql = await _CaptureSqlAsync(
            builder => builder.UseSqlServer("Server=localhost;Database=unused"),
            start,
            end,
            AbortToken
        );

        // PostgreSQL: shifts timestamptz by the offset interval, converts AT TIME ZONE 'UTC', and groups in SQL.
        pgSql.CommandText.Should().Contain("GROUP BY");
        pgSql.CommandText.Should().Contain("AT TIME ZONE 'UTC'");
        pgSql.CommandText.Should().Contain("mins");
        pgSql.CommandText.Should().Contain("date_part('year'");
        pgSql.CommandText.Should().Contain("date_part('month'");
        pgSql.ParameterValues.Should().Contain(120d);

        // SQL Server: converts datetimeoffset AT TIME ZONE 'UTC' to datetime2, shifts via DATEADD(minute, ...), and groups in SQL.
        sqlServerSql.CommandText.Should().Contain("GROUP BY");
        sqlServerSql.CommandText.Should().Contain("AT TIME ZONE 'UTC'");
        sqlServerSql.CommandText.Should().Contain("DATEADD(minute");
        sqlServerSql.CommandText.Should().Contain("DATEPART(year");
        sqlServerSql.CommandText.Should().Contain("DATEPART(month");
        sqlServerSql.ParameterValues.Should().Contain(120d);
    }

    [Fact]
    public async Task should_clamp_december_9999_projection_for_positive_offset_on_postgresql_and_sql_server()
    {
        var start = new DateTimeOffset(9999, 10, 15, 0, 0, 0, TimeSpan.FromHours(2));
        var end = DateTimeOffset.MaxValue;

        var pgSql = await _CaptureSqlAsync(
            builder => builder.UseNpgsql("Host=localhost;Database=unused"),
            start,
            end,
            AbortToken
        );

        var sqlServerSql = await _CaptureSqlAsync(
            builder => builder.UseSqlServer("Server=localhost;Database=unused"),
            start,
            end,
            AbortToken
        );

        pgSql.CommandText.Should().Contain("CASE");
        pgSql.CommandText.Should().Contain("GROUP BY");
        sqlServerSql.CommandText.Should().Contain("CASE");
        sqlServerSql.CommandText.Should().Contain("GROUP BY");
    }

    private static async Task<CapturedCommand> _CaptureSqlAsync(
        Action<DbContextOptionsBuilder<SqlRowDbContext>> configureProvider,
        DateTimeOffset start,
        DateTimeOffset end,
        CancellationToken cancellationToken
    )
    {
        var interceptor = new CaptureSqlInterceptor();
        var optionsBuilder = new DbContextOptionsBuilder<SqlRowDbContext>();
        configureProvider(optionsBuilder);
        optionsBuilder.AddInterceptors(interceptor);

        await using var db = new SqlRowDbContext(optionsBuilder.Options);
        _ = await db.Rows.CountPerMonthAsync(static row => row.CreatedAt, start, end, cancellationToken);

        interceptor.Captured.Should().NotBeNull();
        return interceptor.Captured!;
    }

    private sealed record CapturedCommand(string CommandText, IReadOnlyList<object?> ParameterValues);

    private sealed class CaptureSqlInterceptor : DbCommandInterceptor, IDbConnectionInterceptor
    {
        public CapturedCommand? Captured { get; private set; }

        public ValueTask<InterceptionResult> ConnectionOpeningAsync(
            DbConnection connection,
            ConnectionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default
        ) => ValueTask.FromResult(InterceptionResult.Suppress());

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            var parameters = new object?[command.Parameters.Count];
            for (var i = 0; i < command.Parameters.Count; i++)
            {
                parameters[i] = command.Parameters[i].Value;
            }

            Captured = new CapturedCommand(command.CommandText, parameters);

            using var table = new DataTable();
            table.Columns.Add("Year", typeof(int));
            table.Columns.Add("Month", typeof(int));
            table.Columns.Add("Count", typeof(int));

            return ValueTask.FromResult(InterceptionResult<DbDataReader>.SuppressWithResult(table.CreateDataReader()));
        }
    }

    private sealed class SqlRowDbContext(DbContextOptions<SqlRowDbContext> options) : DbContext(options)
    {
        public DbSet<SqlRow> Rows => Set<SqlRow>();
    }

    private sealed class SqlRow
    {
        public int Id { get; set; }

        public DateTimeOffset CreatedAt { get; set; }
    }
}
