// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Domain;
using Headless.EntityFramework;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;

namespace Tests;

public sealed class SqlServerTemporalDateTimeTests : TestBase
{
    [Fact]
    public void should_build_model_for_sql_server_temporal_tables_and_normalize_user_date_time_properties()
    {
        using var db = new TemporalDbContext(
            new DbContextOptionsBuilder<TemporalDbContext>().UseSqlServer("Server=unreachable.invalid").Options
        );

        var defaultTemporal = db.Model.FindEntityType(typeof(DefaultTemporalItem))!;
        var customTemporal = db.Model.FindEntityType(typeof(CustomTemporalItem))!;

        defaultTemporal
            .FindProperty(nameof(DefaultTemporalItem.OccurredAt))!
            .GetValueConverter()
            .Should()
            .BeOfType<NormalizeDateTimeValueConverter>();
        defaultTemporal
            .FindProperty("SyncedAt")!
            .GetValueConverter()
            .Should()
            .BeOfType<NormalizeDateTimeValueConverter>();

        customTemporal
            .FindProperty(nameof(CustomTemporalItem.OccurredAt))!
            .GetValueConverter()
            .Should()
            .BeOfType<NormalizeDateTimeValueConverter>();
        customTemporal
            .FindComplexProperty(nameof(CustomTemporalItem.Window))!
            .ComplexType.FindProperty(nameof(TemporalWindow.StartsAt))!
            .GetValueConverter()
            .Should()
            .BeOfType<NormalizeDateTimeValueConverter>();

        defaultTemporal
            .FindProperty("PeriodStart")!
            .GetValueConverter()
            .Should()
            .BeOfType<NormalizeDateTimeValueConverter>();
        defaultTemporal
            .FindProperty("PeriodEnd")!
            .GetValueConverter()
            .Should()
            .BeOfType<NormalizeDateTimeValueConverter>();
        customTemporal
            .FindProperty("ValidFrom")!
            .GetValueConverter()
            .Should()
            .BeOfType<NormalizeDateTimeValueConverter>();
        customTemporal
            .FindProperty("ValidTo")!
            .GetValueConverter()
            .Should()
            .BeOfType<NormalizeDateTimeValueConverter>();

        // Verify DDL generation and temporal query translation also succeed with the finalized model
        var script = db.Database.GenerateCreateScript();
        script.Should().Contain("SYSTEM_VERSIONING = ON");

        var temporalSql = db
            .DefaultTemporalItems.TemporalAsOf(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc))
            .ToQueryString();
        temporalSql.Should().Contain("FOR SYSTEM_TIME AS OF");
    }

    public sealed class DefaultTemporalItem : Entity<Guid>
    {
        public DateTime OccurredAt { get; set; }
    }

    public sealed class CustomTemporalItem : Entity<Guid>
    {
        public DateTime OccurredAt { get; set; }

        public TemporalWindow Window { get; set; } = new();
    }

    public sealed class TemporalWindow
    {
        public DateTime StartsAt { get; set; }
    }

    private sealed class TemporalDbContext(DbContextOptions<TemporalDbContext> options) : HeadlessDbContext(options)
    {
        public DbSet<DefaultTemporalItem> DefaultTemporalItems => Set<DefaultTemporalItem>();

        public DbSet<CustomTemporalItem> CustomTemporalItems => Set<CustomTemporalItem>();

        public override string DefaultSchema => "";

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);

            modelBuilder.Entity<DefaultTemporalItem>(b =>
            {
                b.ToTable("DefaultTemporalItems", tb => tb.IsTemporal());
                b.Property<DateTime>("SyncedAt");
            });

            modelBuilder.Entity<CustomTemporalItem>(b =>
            {
                b.ToTable("CustomTemporalItems", tb =>
                    tb.IsTemporal(t =>
                    {
                        t.HasPeriodStart("ValidFrom");
                        t.HasPeriodEnd("ValidTo");
                    })
                );
                b.ComplexProperty(x => x.Window);
            });
        }
    }
}
