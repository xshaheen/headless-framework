// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Tests;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace Tests;

public sealed class RequireConcurrencyTokenTests : TestBase
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        await _connection.OpenAsync(AbortToken);
        await using var db = _CreateContext();
        await db.Database.EnsureCreatedAsync(AbortToken);
        db.Documents.Add(
            new Document
            {
                Id = 1,
                Title = "loaded",
                Version = 7,
                Hash = [1, 2, 3],
                Tag = "abc",
            }
        );
        await db.SaveChangesAsync(AbortToken);
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        await _connection.DisposeAsync();
        await base.DisposeAsyncCore();
    }

    [Fact]
    public async Task should_fail_on_a_stale_scalar_token_and_leave_the_entry_unchanged()
    {
        await using var db = _CreateContext();
        var document = await db.Documents.SingleAsync(AbortToken);
        var version = db.Entry(document).Property(x => x.Version);

        var check = () => version.RequireConcurrencyToken(6);

        check.Should().Throw<DbUpdateConcurrencyException>().WithMessage("*Document.Version*");
        version.OriginalValue.Should().Be(7);
        version.CurrentValue.Should().Be(7);
        db.Entry(document).State.Should().Be(EntityState.Unchanged);
    }

    [Fact]
    public async Task should_compare_a_structural_token_by_content()
    {
        await using var db = _CreateContext();
        var document = await db.Documents.SingleAsync(AbortToken);
        var hash = db.Entry(document).Property(x => x.Hash);

        var stale = () => hash.RequireConcurrencyToken([1, 2, 4]);

        stale.Should().Throw<DbUpdateConcurrencyException>();
        hash.OriginalValue.Should().Equal(1, 2, 3);

        hash.RequireConcurrencyToken([1, 2, 3]);

        db.Entry(document).State.Should().Be(EntityState.Unchanged);
        (await db.SaveChangesAsync(AbortToken)).Should().Be(0, "a matching no-op writes nothing");
    }

    [Fact]
    public async Task should_use_the_mapped_comparer_and_assign_the_expected_value_on_a_match()
    {
        await using var db = _CreateContext();
        var document = await db.Documents.SingleAsync(AbortToken);
        var tag = db.Entry(document).Property(x => x.Tag);

        tag.RequireConcurrencyToken("ABC");

        tag.OriginalValue.Should().Be("ABC");
        db.Entry(document).State.Should().Be(EntityState.Unchanged);
    }

    [Fact]
    public async Task should_check_the_loaded_token_when_the_current_one_was_already_changed()
    {
        await using var db = _CreateContext();
        var document = await db.Documents.SingleAsync(AbortToken);
        document.Version = 8;
        var version = db.Entry(document).Property(x => x.Version);

        var current = () => version.RequireConcurrencyToken(8);

        current.Should().Throw<DbUpdateConcurrencyException>();
        version.RequireConcurrencyToken(7);
        (await db.SaveChangesAsync(AbortToken)).Should().Be(1);
    }

    [Fact]
    public async Task should_check_a_deleted_entity()
    {
        await using var db = _CreateContext();
        var document = await db.Documents.SingleAsync(AbortToken);
        db.Documents.Remove(document);

        var check = () => db.Entry(document).Property(x => x.Version).RequireConcurrencyToken(6);

        check.Should().Throw<DbUpdateConcurrencyException>();
    }

    [Theory]
    [InlineData(EntityState.Detached)]
    [InlineData(EntityState.Added)]
    public async Task should_refuse_an_entity_without_a_loaded_token(EntityState state)
    {
        await using var db = _CreateContext();
        var entry = db.Entry(
            new Document
            {
                Id = 2,
                Title = "new",
                Version = 1,
                Hash = [1],
                Tag = "new",
            }
        );
        entry.State = state;

        var check = () => entry.Property(x => x.Version).RequireConcurrencyToken(1);

        check.Should().Throw<InvalidOperationException>().WithMessage($"*Document.Version*{state}*");
    }

    [Fact]
    public async Task should_refuse_a_property_that_is_not_a_concurrency_token()
    {
        await using var db = _CreateContext();
        var document = await db.Documents.SingleAsync(AbortToken);

        var check = () => db.Entry(document).Property(x => x.Title).RequireConcurrencyToken("loaded");

        check.Should().Throw<InvalidOperationException>().WithMessage("*Document.Title*not a concurrency token*");
    }

    private DocumentDbContext _CreateContext()
    {
        return new(new DbContextOptionsBuilder<DocumentDbContext>().UseSqlite(_connection).Options);
    }

    private sealed class Document
    {
        public int Id { get; set; }

        public required string Title { get; set; }

        public int Version { get; set; }

        public required byte[] Hash { get; set; }

        public required string Tag { get; set; }
    }

    private sealed class DocumentDbContext(DbContextOptions<DocumentDbContext> options) : DbContext(options)
    {
        public DbSet<Document> Documents => Set<Document>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Document>(document =>
            {
                document.Property(x => x.Version).IsConcurrencyToken();
                document.Property(x => x.Hash).IsConcurrencyToken();
                document
                    .Property(x => x.Tag)
                    .IsConcurrencyToken()
                    .Metadata.SetValueComparer(
                        new ValueComparer<string>(
                            (left, right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase),
                            value => StringComparer.OrdinalIgnoreCase.GetHashCode(value)
                        )
                    );
            });
        }
    }
}
