// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Testcontainers;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace Tests;

/// <summary>
/// Proves on each engine's native row version that a checked token fails a stale no-op, writes nothing for a matching
/// one, and still loses to a writer that commits after the check.
/// </summary>
public abstract class RequireConcurrencyTokenTests<TEntity, TToken>(
    Func<TEntity, TToken> readToken,
    IVersionedNoteFixture<TEntity> fixture
) : TestBase
    where TEntity : class, IVersionedNote<TToken>, new()
{
    [Fact]
    public async Task should_fail_a_stale_no_op_and_accept_a_current_one_without_writing()
    {
        var id = await _InsertAsync();
        var stale = await _ReadTokenAsync(id);
        await _UpdateAsync(id, "changed by another writer");
        var current = await _ReadTokenAsync(id);

        await using var db = fixture.CreateContext();
        var note = await db.Set<TEntity>().SingleAsync(x => x.Id == id, AbortToken);
        var version = db.Entry(note).Property(x => x.Version);

        var check = () => version.RequireConcurrencyToken(stale);

        check.Should().Throw<DbUpdateConcurrencyException>();
        version.OriginalValue.Should().BeEquivalentTo(current);
        version.RequireConcurrencyToken(current);
        (await db.SaveChangesAsync(AbortToken)).Should().Be(0);
        (await _ReadTokenAsync(id)).Should().BeEquivalentTo(current);
    }

    [Fact]
    public async Task should_still_conflict_on_save_when_another_writer_commits_after_the_check()
    {
        var id = await _InsertAsync();
        var token = await _ReadTokenAsync(id);

        await using var db = fixture.CreateContext();
        var note = await db.Set<TEntity>().SingleAsync(x => x.Id == id, AbortToken);
        db.Entry(note).Property(x => x.Version).RequireConcurrencyToken(token);
        await _UpdateAsync(id, "winner");
        note.Text = "loser";

        var save = () => db.SaveChangesAsync(AbortToken);

        await save.Should().ThrowAsync<DbUpdateConcurrencyException>();
        await using var read = fixture.CreateContext();
        (await read.Set<TEntity>().SingleAsync(x => x.Id == id, AbortToken)).Text.Should().Be("winner");
    }

    private async Task<Guid> _InsertAsync()
    {
        await using var db = fixture.CreateContext();
        var note = new TEntity { Id = Guid.NewGuid(), Text = "first" };
        db.Add(note);
        await db.SaveChangesAsync(AbortToken);

        return note.Id;
    }

    private async Task _UpdateAsync(Guid id, string text)
    {
        await using var db = fixture.CreateContext();
        (await db.Set<TEntity>().SingleAsync(x => x.Id == id, AbortToken)).Text = text;
        await db.SaveChangesAsync(AbortToken);
    }

    private async Task<TToken> _ReadTokenAsync(Guid id)
    {
        await using var db = fixture.CreateContext();

        return readToken(await db.Set<TEntity>().AsNoTracking().SingleAsync(x => x.Id == id, AbortToken));
    }
}

public interface IVersionedNote<TToken>
{
    Guid Id { get; set; }

    string Text { get; set; }

    TToken Version { get; set; }
}

public interface IVersionedNoteFixture<TEntity>
    where TEntity : class
{
    VersionedNoteDbContext<TEntity> CreateContext();
}

/// <summary>A scalar token: PostgreSQL's <c>xmin</c>.</summary>
public sealed class XminNote : IVersionedNote<uint>
{
    public Guid Id { get; set; }

    public string Text { get; set; } = "";

    public uint Version { get; set; }
}

/// <summary>A structural token: SQL Server's <c>rowversion</c>.</summary>
public sealed class RowVersionNote : IVersionedNote<byte[]>
{
    public Guid Id { get; set; }

    public string Text { get; set; } = "";

    public byte[] Version { get; set; } = [];
}

public sealed class VersionedNoteDbContext<TEntity>(DbContextOptions<VersionedNoteDbContext<TEntity>> options)
    : DbContext(options)
    where TEntity : class
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<TEntity>(note =>
        {
            note.ToTable("VersionedNotes");
            note.Property("Version").IsRowVersion();
        });
    }
}

[UsedImplicitly]
public sealed class PostgreSqlVersionedNoteFixture : HeadlessPostgreSqlFixture, IVersionedNoteFixture<XminNote>
{
    public VersionedNoteDbContext<XminNote> CreateContext()
    {
        return new(new DbContextOptionsBuilder<VersionedNoteDbContext<XminNote>>().UseNpgsql(ConnectionString).Options);
    }

    protected override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        await using var db = CreateContext();
        await db.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
    }
}

[UsedImplicitly]
public sealed class SqlServerVersionedNoteFixture : HeadlessSqlServerFixture, IVersionedNoteFixture<RowVersionNote>
{
    public VersionedNoteDbContext<RowVersionNote> CreateContext()
    {
        return new(
            new DbContextOptionsBuilder<VersionedNoteDbContext<RowVersionNote>>().UseSqlServer(ConnectionString).Options
        );
    }

    protected override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        await using var db = CreateContext();
        await db.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
    }
}

public sealed class PostgreSqlRequireConcurrencyTokenTests(PostgreSqlVersionedNoteFixture fixture)
    : RequireConcurrencyTokenTests<XminNote, uint>(static note => note.Version, fixture),
        IClassFixture<PostgreSqlVersionedNoteFixture>;

public sealed class SqlServerRequireConcurrencyTokenTests(SqlServerVersionedNoteFixture fixture)
    : RequireConcurrencyTokenTests<RowVersionNote, byte[]>(static note => note.Version, fixture),
        IClassFixture<SqlServerVersionedNoteFixture>;
