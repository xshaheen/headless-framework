// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.AuditLog;
using Headless.EntityFramework;
using Headless.Testing.Tests;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Covers a caller that keeps its changes pending until its own transaction has committed: after a rollback the same
/// context saves them again, and EF Core still holds what the database generated for the first save.
/// </summary>
public sealed class RepeatedSaveAuditTests : TestBase
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_audit_the_keys_of_the_repeated_save_when_the_first_one_was_rolled_back(bool synchronous)
    {
        // given
        var store = new RecordingStore();
        await using var harness = await Harness.CreateAsync(store);
        await using var scope = harness.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AlbumDbContext>();
        var track = new Track { Name = "first" };
        var album = new Album { Title = "live", Tracks = [track] };
        db.Add(album);
        await _SaveAndRollBackAsync(db, synchronous);
        store.Saved.Clear();

        // SQLite hands a rolled-back key out again, which a sequence or an identity column never does, so other rows
        // take the keys of the first save.
        await db.Database.ExecuteSqlRawAsync(
            """
            INSERT INTO "Albums" ("Title") VALUES ('other');
            INSERT INTO "Tracks" ("AlbumId", "Name") VALUES (1, 'other'), (1, 'another');
            """,
            AbortToken
        );

        // when
        await _SaveAsync(db, acceptAllChangesOnSuccess: true, synchronous);

        // then
        (album.Id, track.Id, track.AlbumId).Should().Be((2, 3, 2));
        store.Saved.Should().HaveCount(2);

        var albumAudit = store.AuditOf<Album>();
        albumAudit.EntityId.Should().Be("2");
        albumAudit.NewValues.Should().Contain(nameof(Album.Id), 2);

        var trackAudit = store.AuditOf<Track>();
        trackAudit.EntityId.Should().Be("3");
        trackAudit.NewValues.Should().Contain(nameof(Track.Id), 3).And.Contain(nameof(Track.AlbumId), 2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_not_audit_a_computed_value_of_the_rolled_back_save_as_a_change(bool synchronous)
    {
        // given
        var store = new RecordingStore();
        await using var harness = await Harness.CreateAsync(store);
        await using var scope = harness.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AlbumDbContext>();
        var album = new Album { Title = "live" };
        db.Add(album);
        await db.SaveChangesAsync(AbortToken);

        album.Title = "studio";
        await _SaveAndRollBackAsync(db, synchronous);
        store.Saved.Clear();

        // when
        await _SaveAsync(db, acceptAllChangesOnSuccess: true, synchronous);

        // then
        album.TitleUpper.Should().Be("STUDIO");
        var audit = store.Saved.Should().ContainSingle().Subject;
        audit.ChangedFields.Should().Equal(nameof(Album.Title));
        audit.OldValues.Should().Equal(new Dictionary<string, object?> { [nameof(Album.Title)] = "live" });
        audit.NewValues.Should().Equal(new Dictionary<string, object?> { [nameof(Album.Title)] = "studio" });
    }

    private static async Task _SaveAndRollBackAsync(AlbumDbContext db, bool synchronous)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(AbortToken);
        await _SaveAsync(db, acceptAllChangesOnSuccess: false, synchronous);
        await transaction.RollbackAsync(AbortToken);
    }

    private static Task<int> _SaveAsync(AlbumDbContext db, bool acceptAllChangesOnSuccess, bool synchronous)
    {
        return synchronous
            ? Task.FromResult(db.SaveChanges(acceptAllChangesOnSuccess))
            : db.SaveChangesAsync(acceptAllChangesOnSuccess, AbortToken);
    }

    public sealed class Album
    {
        public int Id { get; set; }
        public string Title { get; set; } = "";
        public string TitleUpper { get; private set; } = "";
        public List<Track> Tracks { get; set; } = [];
    }

    public sealed class Track
    {
        public int Id { get; set; }
        public int AlbumId { get; set; }
        public string Name { get; set; } = "";
    }

    public sealed class AlbumDbContext(DbContextOptions<AlbumDbContext> options) : HeadlessDbContext(options)
    {
        public DbSet<Album> Albums => Set<Album>();
        public DbSet<Track> Tracks => Set<Track>();

        public override string? DefaultSchema => null;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);

            modelBuilder.Entity<Album>(album =>
            {
                album.IsAudited();
                album.Property(x => x.TitleUpper).HasComputedColumnSql("upper(\"Title\")", stored: true);
            });
            modelBuilder.Entity<Track>().IsAudited();
        }
    }

    private sealed class RecordingStore : IAuditLogStore
    {
        public List<AuditLogEntryData> Saved { get; } = [];

        public bool AddsToSavingContext => false;

        public AuditLogEntryData AuditOf<TEntity>()
        {
            return Saved.Single(static entry =>
                string.Equals(entry.EntityType, typeof(TEntity).FullName, StringComparison.Ordinal)
            );
        }

        public IReadOnlyList<IAuditLogStoreEntry> Save(IReadOnlyList<AuditLogEntryData> entries, object savingContext)
        {
            Saved.AddRange(entries);

            return [.. entries.Select(_ => NoopEntry.Instance)];
        }

        public Task<IReadOnlyList<IAuditLogStoreEntry>> SaveAsync(
            IReadOnlyList<AuditLogEntryData> entries,
            object savingContext,
            CancellationToken cancellationToken = default
        )
        {
            return Task.FromResult(Save(entries, savingContext));
        }
    }

    private sealed class NoopEntry : IAuditLogStoreEntry
    {
        public static readonly NoopEntry Instance = new();

        public void DiscardPendingChanges() { }

        public void ReleaseAfterCommit() { }
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly SqliteConnection _connection = new("Data Source=:memory:");
        private ServiceProvider _provider = null!;

        public static async Task<Harness> CreateAsync(RecordingStore store)
        {
            var harness = new Harness();
            await harness._connection.OpenAsync(AbortToken);

            var services = new ServiceCollection();
            services.AddLogging();
            services.Configure<AuditLogOptions>(static options => options.IsEnabled = true);
            services.AddSingleton<IAuditLogStore>(store);
            services.AddHeadlessDbContext<AlbumDbContext>(options => options.UseSqlite(harness._connection));
            harness._provider = services.BuildServiceProvider();

            await using var scope = harness.CreateScope();
            await scope.ServiceProvider.GetRequiredService<AlbumDbContext>().Database.EnsureCreatedAsync(AbortToken);

            return harness;
        }

        public AsyncServiceScope CreateScope()
        {
            return _provider.CreateAsyncScope();
        }

        public async ValueTask DisposeAsync()
        {
            await _provider.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }
}
