// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Domain;
using Headless.EntityFramework;
using Headless.Testing.Tests;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class DateTimeNormalizationTests : TestBase
{
    [Fact]
    public void should_normalize_date_time_properties_declared_on_a_derived_type()
    {
        var derived = _Model().FindEntityType(typeof(DerivedEvent))!;

        derived
            .FindProperty(nameof(DerivedEvent.ShippedAt))!
            .GetValueConverter()
            .Should()
            .BeOfType<NormalizeDateTimeValueConverter>();
        derived
            .FindProperty(nameof(DerivedEvent.DeliveredAt))!
            .GetValueConverter()
            .Should()
            .BeOfType<NullableNormalizeDateTimeValueConverter>();
    }

    [Fact]
    public void should_normalize_date_time_properties_declared_on_the_root_type()
    {
        var root = _Model().FindEntityType(typeof(BaseEvent))!;

        root.FindProperty(nameof(BaseEvent.OccurredAt))!
            .GetValueConverter()
            .Should()
            .BeOfType<NormalizeDateTimeValueConverter>();
    }

    [Fact]
    public void should_normalize_date_time_properties_declared_on_an_owned_type()
    {
        var owned = _Model()
            .FindEntityType(typeof(BaseEvent))!
            .FindNavigation(nameof(BaseEvent.Window))!
            .TargetEntityType;

        owned
            .FindProperty(nameof(DeliveryWindow.OpensAt))!
            .GetValueConverter()
            .Should()
            .BeOfType<NormalizeDateTimeValueConverter>();
        owned
            .FindProperty(nameof(DeliveryWindow.ClosesAt))!
            .GetValueConverter()
            .Should()
            .BeOfType<NullableNormalizeDateTimeValueConverter>();
    }

    [Fact]
    public async Task should_normalize_date_time_properties_in_complex_types_nested_complex_types_and_complex_collections()
    {
        var entity = _Model().FindEntityType(typeof(ComplexEvent))!;

        var schedule = entity.FindComplexProperty(nameof(ComplexEvent.Schedule))!.ComplexType;
        schedule
            .FindProperty(nameof(EventSchedule.StartsAt))!
            .GetValueConverter()
            .Should()
            .BeOfType<NormalizeDateTimeValueConverter>();
        schedule
            .FindProperty(nameof(EventSchedule.EndsAt))!
            .GetValueConverter()
            .Should()
            .BeOfType<NullableNormalizeDateTimeValueConverter>();

        var cutoff = schedule.FindComplexProperty(nameof(EventSchedule.Cutoff))!.ComplexType;
        cutoff
            .FindProperty(nameof(CutoffWindow.DeadlineAt))!
            .GetValueConverter()
            .Should()
            .BeOfType<NormalizeDateTimeValueConverter>();
        cutoff
            .FindProperty(nameof(CutoffWindow.GraceEndsAt))!
            .GetValueConverter()
            .Should()
            .BeOfType<NullableNormalizeDateTimeValueConverter>();

        var checkpoints = entity.FindComplexProperty(nameof(ComplexEvent.Checkpoints))!.ComplexType;
        checkpoints
            .FindProperty(nameof(EventCheckpoint.ReachedAt))!
            .GetValueConverter()
            .Should()
            .BeOfType<NormalizeDateTimeValueConverter>();
        checkpoints
            .FindProperty(nameof(EventCheckpoint.VerifiedAt))!
            .GetValueConverter()
            .Should()
            .BeOfType<NullableNormalizeDateTimeValueConverter>();

        // Round-trip through SQLite to prove the reloaded DateTime values carry DateTimeKind.Utc
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(AbortToken);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessDbContext<EventsDbContext>(options => options.UseSqlite(connection)).AddDomainEvents();
        await using var provider = services.BuildServiceProvider();

        await using (var initScope = provider.CreateAsyncScope())
        {
            var init = initScope.ServiceProvider.GetRequiredService<EventsDbContext>();
            await init.Database.EnsureCreatedAsync(AbortToken);
            var ev = new ComplexEvent
            {
                Id = Guid.CreateVersion7(),
                Schedule = new EventSchedule
                {
                    StartsAt = new DateTime(2026, 5, 1, 10, 0, 0, DateTimeKind.Unspecified),
                    EndsAt = new DateTime(2026, 5, 1, 12, 0, 0, DateTimeKind.Unspecified),
                    Cutoff = new CutoffWindow
                    {
                        DeadlineAt = new DateTime(2026, 5, 1, 9, 0, 0, DateTimeKind.Unspecified),
                        GraceEndsAt = new DateTime(2026, 5, 1, 9, 30, 0, DateTimeKind.Unspecified),
                    },
                },
                Checkpoints =
                [
                    new EventCheckpoint
                    {
                        ReachedAt = new DateTime(2026, 5, 1, 11, 0, 0, DateTimeKind.Unspecified),
                        VerifiedAt = new DateTime(2026, 5, 1, 11, 15, 0, DateTimeKind.Unspecified),
                    },
                ],
            };
            ev.SetFieldOnlyValues(
                new DateTime(2026, 5, 1, 8, 0, 0, DateTimeKind.Unspecified),
                new DateTime(2026, 5, 1, 8, 30, 0, DateTimeKind.Unspecified)
            );
            var entry = init.ComplexEvents.Add(ev);
            entry.Property("SyncedAt").CurrentValue = new DateTime(2026, 5, 1, 7, 0, 0, DateTimeKind.Unspecified);
            entry.Property("ArchivedAt").CurrentValue = new DateTime(2026, 5, 1, 7, 30, 0, DateTimeKind.Unspecified);
            await init.SaveChangesAsync(AbortToken);
        }

        await using var verifyScope = provider.CreateAsyncScope();
        var verify = verifyScope.ServiceProvider.GetRequiredService<EventsDbContext>();
        var loaded = await verify.ComplexEvents.SingleAsync(AbortToken);
        loaded.Schedule.StartsAt.Kind.Should().Be(DateTimeKind.Utc);
        loaded.Schedule.EndsAt!.Value.Kind.Should().Be(DateTimeKind.Utc);
        loaded.Schedule.Cutoff.DeadlineAt.Kind.Should().Be(DateTimeKind.Utc);
        loaded.Schedule.Cutoff.GraceEndsAt!.Value.Kind.Should().Be(DateTimeKind.Utc);
        loaded.Checkpoints[0].ReachedAt.Kind.Should().Be(DateTimeKind.Utc);
        loaded.Checkpoints[0].VerifiedAt!.Value.Kind.Should().Be(DateTimeKind.Utc);
        loaded.FieldOnlyRecordedAt.Kind.Should().Be(DateTimeKind.Utc);
        loaded.FieldOnlyClearedAt!.Value.Kind.Should().Be(DateTimeKind.Utc);
        ((DateTime)verify.Entry(loaded).Property("SyncedAt").CurrentValue!).Kind.Should().Be(DateTimeKind.Utc);
        ((DateTime)verify.Entry(loaded).Property("ArchivedAt").CurrentValue!).Kind.Should().Be(DateTimeKind.Utc);
    }

    [Fact]
    public void should_normalize_shadow_and_backing_field_only_date_time_properties()
    {
        var entity = _Model().FindEntityType(typeof(ComplexEvent))!;

        entity.FindProperty("SyncedAt")!.GetValueConverter().Should().BeOfType<NormalizeDateTimeValueConverter>();
        entity
            .FindProperty("ArchivedAt")!
            .GetValueConverter()
            .Should()
            .BeOfType<NullableNormalizeDateTimeValueConverter>();
        entity
            .FindProperty(nameof(ComplexEvent.FieldOnlyRecordedAt))!
            .GetValueConverter()
            .Should()
            .BeOfType<NormalizeDateTimeValueConverter>();
        entity
            .FindProperty(nameof(ComplexEvent.FieldOnlyClearedAt))!
            .GetValueConverter()
            .Should()
            .BeOfType<NullableNormalizeDateTimeValueConverter>();
    }

    [Fact]
    public void should_keep_explicit_converter_configured_by_the_application()
    {
        var entity = _Model().FindEntityType(typeof(ComplexEvent))!;

        entity
            .FindProperty(nameof(ComplexEvent.CustomConvertedAt))!
            .GetValueConverter()
            .Should()
            .BeOfType<TicksDateTimeConverter>();
        entity
            .FindComplexProperty(nameof(ComplexEvent.Schedule))!
            .ComplexType.FindProperty(nameof(EventSchedule.CustomConvertedAt))!
            .GetValueConverter()
            .Should()
            .BeOfType<TicksDateTimeConverter>();
    }

    private static IModel _Model()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        using var db = new EventsDbContext(
            new DbContextOptionsBuilder<EventsDbContext>().UseSqlite(connection).Options
        );

        return db.Model;
    }

    public class BaseEvent : Entity<Guid>
    {
        public DateTime OccurredAt { get; set; }

        public DeliveryWindow Window { get; set; } = new();
    }

    public sealed class DeliveryWindow
    {
        public DateTime OpensAt { get; set; }

        public DateTime? ClosesAt { get; set; }
    }

    public sealed class DerivedEvent : BaseEvent
    {
        public DateTime ShippedAt { get; set; }

        public DateTime? DeliveredAt { get; set; }
    }

    public sealed class ComplexEvent : Entity<Guid>
    {
#pragma warning disable IDE0032 // Explicit backing fields keep PropertyInfo.CanWrite false so the test exercises field-backed DateTime mapping.
        private DateTime _fieldOnlyRecordedAt;
        private DateTime? _fieldOnlyClearedAt;
#pragma warning restore IDE0032

        public EventSchedule Schedule { get; set; } = new();

        public List<EventCheckpoint> Checkpoints { get; set; } = [];

        public DateTime FieldOnlyRecordedAt => _fieldOnlyRecordedAt;

        public DateTime? FieldOnlyClearedAt => _fieldOnlyClearedAt;

        public DateTime CustomConvertedAt { get; set; }

        public void SetFieldOnlyValues(DateTime recordedAt, DateTime? clearedAt)
        {
            _fieldOnlyRecordedAt = recordedAt;
            _fieldOnlyClearedAt = clearedAt;
        }
    }

    public sealed class EventSchedule
    {
        public DateTime StartsAt { get; set; }

        public DateTime? EndsAt { get; set; }

        public DateTime CustomConvertedAt { get; set; }

        public CutoffWindow Cutoff { get; set; } = new();
    }

    public sealed class CutoffWindow
    {
        public DateTime DeadlineAt { get; set; }

        public DateTime? GraceEndsAt { get; set; }
    }

    public sealed class EventCheckpoint
    {
        public DateTime ReachedAt { get; set; }

        public DateTime? VerifiedAt { get; set; }
    }

    private sealed class TicksDateTimeConverter() : ValueConverter<DateTime, long>(v => v.Ticks, v => new DateTime(v));

    private sealed class EventsDbContext(DbContextOptions<EventsDbContext> options) : HeadlessDbContext(options)
    {
        public DbSet<BaseEvent> Events => Set<BaseEvent>();

        public DbSet<DerivedEvent> DerivedEvents => Set<DerivedEvent>();

        public DbSet<ComplexEvent> ComplexEvents => Set<ComplexEvent>();

        public override string DefaultSchema => "";

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<BaseEvent>().OwnsOne(x => x.Window);
            modelBuilder.Entity<ComplexEvent>(b =>
            {
                b.Property<DateTime>("SyncedAt");
                b.Property<DateTime?>("ArchivedAt");
                b.Property(x => x.FieldOnlyRecordedAt)
                    .HasField("_fieldOnlyRecordedAt")
                    .UsePropertyAccessMode(PropertyAccessMode.Field);
                b.Property(x => x.FieldOnlyClearedAt)
                    .HasField("_fieldOnlyClearedAt")
                    .UsePropertyAccessMode(PropertyAccessMode.Field);
                b.Property(x => x.CustomConvertedAt).HasConversion(new TicksDateTimeConverter());
                b.ComplexProperty(
                    x => x.Schedule,
                    s =>
                    {
                        s.Property(x => x.CustomConvertedAt).HasConversion(new TicksDateTimeConverter());
                        s.ComplexProperty(x => x.Cutoff);
                    }
                );
                b.ComplexCollection(x => x.Checkpoints, c => c.ToJson());
            });
        }
    }
}
