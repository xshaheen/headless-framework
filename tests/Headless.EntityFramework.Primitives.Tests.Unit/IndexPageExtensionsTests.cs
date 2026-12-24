// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Tests;

public sealed class IndexPageExtensionsTests : TestBase
{
    [Fact]
    public async Task should_return_only_the_requested_page_and_the_total_when_index_and_size_are_given()
    {
        // given
        await using var fixture = await SqlitePageFixture.CreateAsync(AbortToken);

        // when
        var page = await fixture
            .Context.Rows.OrderBy(static row => row.Position)
            .ToIndexPageAsync(index: 1, size: 4, cancellationToken: AbortToken);

        // then
        page.Index.Should().Be(1);
        page.Size.Should().Be(4);
        page.TotalItems.Should().Be(9);
        page.Items.Select(static row => row.Position).Should().Equal(5, 6, 7, 8);
    }

    [Fact]
    public async Task should_return_only_the_requested_projected_page_when_a_request_is_given()
    {
        // given
        await using var fixture = await SqlitePageFixture.CreateAsync(AbortToken);
        var request = new IndexPageRequest { Index = 0, Size = 3 };

        // when
        var page = await fixture
            .Context.Rows.OrderByDescending(static row => row.Position)
            .ThenBy(static row => row.Id)
            .ToIndexPageAsync(static row => row.Name, request, AbortToken);

        // then
        page.Index.Should().Be(0);
        page.Size.Should().Be(3);
        page.TotalItems.Should().Be(9);
        page.Items.Should().Equal("row-9", "row-8", "row-7");
    }

    [Fact]
    public async Task should_preserve_tie_breaker_order_across_projected_pages_when_primary_sort_key_ties()
    {
        // given
        await using var fixture = await SqlitePageFixture.CreateAsync(AbortToken);
        await fixture.Context.Rows.ExecuteUpdateAsync(
            static setters => setters.SetProperty(static row => row.Position, 1),
            AbortToken
        );

        var query = fixture.Context.Rows.OrderBy(static row => row.Position).ThenByDescending(static row => row.Id);

        // when
        var page0 = await query.ToIndexPageAsync(static row => row.Name, index: 0, size: 3, AbortToken);
        var page1 = await query.ToIndexPageAsync(static row => row.Name, index: 1, size: 3, AbortToken);

        // then
        page0.TotalItems.Should().Be(9);
        page0.Items.Should().Equal("row-9", "row-8", "row-7");
        page1.Items.Should().Equal("row-6", "row-5", "row-4");
    }

    [Fact]
    public async Task should_return_all_projected_rows_as_one_page_when_unpaged_selector_overload_is_called()
    {
        // given
        await using var fixture = await SqlitePageFixture.CreateAsync(AbortToken);

        // when
        var page = await fixture
            .Context.Rows.OrderBy(static row => row.Position)
            .ThenBy(static row => row.Id)
            .ToIndexPageAsync(static row => row.Name, AbortToken);

        // then
        page.Index.Should().Be(0);
        page.Size.Should().Be(9);
        page.TotalItems.Should().Be(9);
        page.Items.Should().Equal("row-1", "row-2", "row-3", "row-4", "row-5", "row-6", "row-7", "row-8", "row-9");
    }

    [Fact]
    public async Task should_throw_instead_of_reading_every_row_when_the_request_is_null()
    {
        // given
        await using var fixture = await SqlitePageFixture.CreateAsync(AbortToken);
        IIndexPageRequest request = null!;

        // when
        Func<Task> action = async () => await fixture.Context.Rows.ToIndexPageAsync(request, AbortToken);

        // then
        await action.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task should_return_only_the_requested_page_and_the_total_when_a_request_is_given()
    {
        // given
        await using var fixture = await SqlitePageFixture.CreateAsync(AbortToken);
        var request = new IndexPageRequest { Index = 1, Size = 4 };

        // when
        var page = await fixture
            .Context.Rows.OrderByDescending(static row => row.Position)
            .ThenBy(static row => row.Id)
            .ToIndexPageAsync(request, AbortToken);

        // then
        page.Index.Should().Be(1);
        page.Size.Should().Be(4);
        page.TotalItems.Should().Be(9);
        page.Items.Select(static row => row.Position).Should().Equal(5, 4, 3, 2);
    }

    [Fact]
    public async Task should_throw_instead_of_reading_every_projected_row_when_the_request_is_null()
    {
        // given
        await using var fixture = await SqlitePageFixture.CreateAsync(AbortToken);
        IIndexPageRequest request = null!;

        // when
        Func<Task> action = async () =>
            await fixture.Context.Rows.ToIndexPageAsync(static row => row.Name, request, AbortToken);

        // then
        await action.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task should_throw_when_the_selector_is_null()
    {
        // given
        await using var fixture = await SqlitePageFixture.CreateAsync(AbortToken);
        System.Linq.Expressions.Expression<Func<PageRow, string>> selector = null!;

        // when
        Func<Task> pagedAction = async () =>
            await fixture.Context.Rows.ToIndexPageAsync(selector, index: 0, size: 4, AbortToken);
        Func<Task> unpagedAction = async () => await fixture.Context.Rows.ToIndexPageAsync(selector, AbortToken);

        // then
        await pagedAction.Should().ThrowAsync<ArgumentNullException>();
        await unpagedAction.Should().ThrowAsync<ArgumentNullException>();
    }

    [Theory]
    [InlineData(-4, 4, -1)]
    [InlineData(int.MaxValue, 2, int.MaxValue)]
    public async Task should_return_an_empty_page_when_the_requested_offset_is_not_representable(
        int index,
        int size,
        int expectedIndex
    )
    {
        await using var fixture = await SqlitePageFixture.CreateAsync(AbortToken);

        var page = await fixture.Context.Rows.ToIndexPageAsync(index, size, AbortToken);
        var projected = await fixture.Context.Rows.ToIndexPageAsync(static row => row.Name, index, size, AbortToken);

        page.Index.Should().Be(expectedIndex);
        page.TotalItems.Should().Be(9);
        page.Items.Should().BeEmpty();

        projected.Index.Should().Be(expectedIndex);
        projected.TotalItems.Should().Be(9);
        projected.Items.Should().BeEmpty();
    }

    [Fact]
    public async Task should_return_requested_metadata_without_querying_a_page_when_source_is_empty()
    {
        await using var fixture = await SqlitePageFixture.CreateAsync(AbortToken);
        await fixture.Context.Rows.ExecuteDeleteAsync(AbortToken);

        var page = await fixture
            .Context.Rows.OrderBy(static row => row.Position)
            .ToIndexPageAsync(index: -2, size: 4, cancellationToken: AbortToken);
        var projected = await fixture
            .Context.Rows.OrderBy(static row => row.Position)
            .ToIndexPageAsync(static row => row.Name, index: -2, size: 4, cancellationToken: AbortToken);

        page.Index.Should().Be(-2);
        page.Size.Should().Be(4);
        page.TotalItems.Should().Be(0);
        page.Items.Should().BeEmpty();

        projected.Index.Should().Be(-2);
        projected.Size.Should().Be(4);
        projected.TotalItems.Should().Be(0);
        projected.Items.Should().BeEmpty();
    }

    [Fact]
    public async Task should_propagate_cancellation_before_materializing_a_page()
    {
        await using var fixture = await SqlitePageFixture.CreateAsync(AbortToken);
        var cancellationToken = new CancellationToken(canceled: true);

        Func<Task> action = async () =>
            await fixture.Context.Rows.ToIndexPageAsync(index: 0, size: 4, cancellationToken);

        await action.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task should_return_partial_last_page_when_negative_index_targets_last_page()
    {
        // given
        await using var fixture = await SqlitePageFixture.CreateAsync(AbortToken);

        // when
        var page = await fixture
            .Context.Rows.OrderBy(static row => row.Position)
            .ThenBy(static row => row.Id)
            .ToIndexPageAsync(index: -1, size: 4, cancellationToken: AbortToken);

        // then
        page.Index.Should().Be(2);
        page.TotalItems.Should().Be(9);
        page.TotalPages.Should().Be(3);
        page.HasPrevious.Should().BeTrue();
        page.HasNext.Should().BeFalse();
        page.Items.Select(static row => row.Position).Should().Equal(9);
    }

    [Fact]
    public async Task should_translate_negative_index_page_to_sql_skip_take_when_ordered()
    {
        // given
        await using var fixture = await SqlitePageFixture.CreateAsync(AbortToken);

        // when
        var page = await fixture
            .Context.Rows.OrderBy(static row => row.Position)
            .ThenBy(static row => row.Id)
            .ToIndexPageAsync(index: -2, size: 4, cancellationToken: AbortToken);

        // then
        page.Index.Should().Be(1);
        page.Items.Select(static row => row.Position).Should().Equal(5, 6, 7, 8);
    }

    [Fact]
    public async Task should_translate_negative_index_projected_page_to_sql_skip_take_when_ordered()
    {
        // given
        await using var fixture = await SqlitePageFixture.CreateAsync(AbortToken);

        // when
        var page = await fixture
            .Context.Rows.OrderBy(static row => row.Position)
            .ThenBy(static row => row.Id)
            .ToIndexPageAsync(static row => row.Name, index: -1, size: 4, cancellationToken: AbortToken);

        // then
        page.Index.Should().Be(2);
        page.Items.Should().Equal("row-9");
    }

    private sealed class SqlitePageFixture : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;

        private SqlitePageFixture(SqliteConnection connection, PageDbContext context)
        {
            _connection = connection;
            Context = context;
        }

        public PageDbContext Context { get; }

        public static async Task<SqlitePageFixture> CreateAsync(CancellationToken cancellationToken)
        {
            var connection = new SqliteConnection("DataSource=:memory:");
            await connection.OpenAsync(cancellationToken);

            var options = new DbContextOptionsBuilder<PageDbContext>().UseSqlite(connection).Options;
            var context = new PageDbContext(options);

            try
            {
                await context.Database.EnsureCreatedAsync(cancellationToken);

                context.Rows.AddRange(
                    Enumerable
                        .Range(1, 9)
                        .Select(static index => new PageRow { Position = index, Name = $"row-{index}" })
                );

                await context.SaveChangesAsync(cancellationToken);

                return new(connection, context);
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

    private sealed class PageDbContext(DbContextOptions<PageDbContext> options) : DbContext(options)
    {
        public DbSet<PageRow> Rows => Set<PageRow>();
    }

    private sealed class PageRow
    {
        public int Id { get; set; }

        public int Position { get; set; }

        public required string Name { get; init; }
    }
}
