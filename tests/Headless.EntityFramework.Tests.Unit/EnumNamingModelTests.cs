// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Domain;
using Headless.EntityFramework;
using Headless.Primitives;
using Headless.Serializer;
using Headless.Testing.Tests;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using File = Headless.Primitives.File;

namespace Tests;

/// <summary>Pins what a host's enum naming changes in the database, read back as the raw column text.</summary>
public sealed class EnumNamingModelTests : TestBase
{
    private const string _Columns =
        """SELECT "State", "Optional", "States", "Access", "Numbered", "Detail_State", "Kind", "ExtraProperties", "Owned", "Document", "Rank" FROM "WorkItem" """;

    [Fact]
    public async Task should_store_every_application_enum_by_the_policy_when_storage_follows_it()
    {
        await using var connection = await _OpenAsync();
        await using var provider = _Provider(connection, EnumStorageNaming.SamePolicy);

        await _SaveAsync(provider);

        (await _ReadRowAsync(connection))
            .Should()
            .Equal(
                "in_progress",
                "on_hold",
                """["in_progress","done"]""",
                "can_read, can_write",
                // The property's own conversion wins.
                "1",
                "in_progress",
                // A framework enum keeps its member name: framework queries and index filters name it.
                nameof(EnumStorageNaming.SamePolicy),
                """{"state":"in_progress"}""",
                """{"State":"in_progress"}""",
                """{"Kind":"SamePolicy","State":"in_progress","Lines":[{"State":"in_progress"}]}""",
                "top_rank"
            );
        await _ShouldReadBackAsync(provider);
    }

    [Fact]
    public async Task should_keep_member_names_in_columns_and_follow_the_policy_in_json_when_storage_keeps_them()
    {
        await using var connection = await _OpenAsync();
        await using var provider = _Provider(connection, EnumStorageNaming.MemberName);

        await _SaveAsync(provider);

        (await _ReadRowAsync(connection))
            .Should()
            .Equal(
                "InProgress",
                "OnHold",
                "[1,0]",
                "CanRead, CanWrite",
                "1",
                "InProgress",
                nameof(EnumStorageNaming.SamePolicy),
                """{"state":"in_progress"}""",
                """{"State":"InProgress"}""",
                """{"Kind":"SamePolicy","State":"InProgress","Lines":[{"State":"InProgress"}]}""",
                "TopRank"
            );
        await _ShouldReadBackAsync(provider);
    }

    [Fact]
    public async Task should_store_what_it_always_stored_without_a_naming()
    {
        await using var connection = await _OpenAsync();
        await using var provider = _Provider(connection, storage: null);

        await _SaveAsync(provider);

        (await _ReadRowAsync(connection))
            .Should()
            .Equal(
                "InProgress",
                "OnHold",
                "[1,0]",
                "CanRead, CanWrite",
                "1",
                "InProgress",
                nameof(EnumStorageNaming.SamePolicy),
                """{"state":"inProgress"}""",
                """{"State":"InProgress"}""",
                """{"Kind":"SamePolicy","State":"InProgress","Lines":[{"State":"InProgress"}]}""",
                "TopRank"
            );
        await _ShouldReadBackAsync(provider);
    }

    [Fact]
    public async Task should_filter_and_sort_by_a_value_stored_by_the_policy()
    {
        await using var connection = await _OpenAsync();
        await using var provider = _Provider(connection, EnumStorageNaming.SamePolicy);
        await _SaveAsync(provider);
        await using var scope = provider.CreateAsyncScope();
        var items = scope.ServiceProvider.GetRequiredService<WorkDbContext>().Set<WorkItem>();
        WorkItemState[] wanted = [WorkItemState.InProgress, WorkItemState.OnHold];

        (await items.CountAsync(x => x.State == WorkItemState.InProgress, AbortToken)).Should().Be(1);
        (await items.CountAsync(x => x.State == WorkItemState.Done, AbortToken)).Should().Be(0);
        (await items.CountAsync(x => wanted.Contains(x.State), AbortToken)).Should().Be(1);
        (await items.CountAsync(x => x.Owned.State == WorkItemState.InProgress, AbortToken)).Should().Be(1);
        (await items.CountAsync(x => x.Document.State == WorkItemState.InProgress, AbortToken)).Should().Be(1);
        (await items.CountAsync(x => x.Optional == null, AbortToken)).Should().Be(0);
        (await items.CountAsync(x => x.States.Contains(WorkItemState.InProgress), AbortToken)).Should().Be(1);
    }

    [Fact]
    public async Task should_name_the_enum_and_the_way_out_when_a_row_keeps_the_old_spelling()
    {
        await using var connection = await _OpenAsync();
        await using var provider = _Provider(connection, EnumStorageNaming.SamePolicy);
        await _SaveAsync(provider);
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """UPDATE "WorkItem" SET "State" = 'InProgress'""";
            await command.ExecuteNonQueryAsync(AbortToken);
        }

        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<WorkDbContext>();
        var read = () => db.Set<WorkItem>().SingleAsync(AbortToken);

        (await read.Should().ThrowAsync<InvalidOperationException>()).WithMessage(
            "*'InProgress'*WorkItemState*EnumStorageNaming.MemberName*"
        );
    }

    [Fact]
    public async Task should_give_two_hosts_of_one_process_their_own_model()
    {
        await using var namedConnection = await _OpenAsync();
        await using var plainConnection = await _OpenAsync();
        await using var named = _Provider(namedConnection, EnumStorageNaming.SamePolicy);
        await using var plain = _Provider(plainConnection, storage: null);

        await _SaveAsync(named);
        await _SaveAsync(plain);

        (await _ReadRowAsync(namedConnection))[0].Should().Be("in_progress");
        (await _ReadRowAsync(plainConnection))[0].Should().Be("InProgress");
    }

    [Fact]
    public async Task should_read_an_extra_property_back_and_see_only_a_real_change_to_it()
    {
        await using var connection = await _OpenAsync();
        await using var provider = _Provider(connection, EnumStorageNaming.SamePolicy);
        await _SaveAsync(provider);
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<WorkDbContext>();
        var item = await db.Set<WorkItem>().SingleAsync(AbortToken);

        item.GetProperty<WorkItemState>("state").Should().Be(WorkItemState.InProgress);

        item.SetProperty("state", WorkItemState.InProgress);
        db.ChangeTracker.DetectChanges();
        db.Entry(item).Property(x => x.ExtraProperties).IsModified.Should().BeFalse();

        item.SetProperty("state", WorkItemState.OnHold);
        db.ChangeTracker.DetectChanges();
        db.Entry(item).Property(x => x.ExtraProperties).IsModified.Should().BeTrue();
    }

    [Fact]
    public async Task should_compare_every_json_column_by_the_text_the_naming_stores()
    {
        await using var connection = await _OpenAsync();
        await using var provider = _Provider(connection, EnumStorageNaming.SamePolicy);
        await using var scope = provider.CreateAsyncScope();
        var type = scope.ServiceProvider.GetRequiredService<WorkDbContext>().Model.FindEntityType(typeof(MediaItem))!;
        File reloaded = _File("in_progress");
        File assigned = _File(WorkItemState.InProgress);

        type.FindProperty(nameof(MediaItem.File))!.GetValueComparer().Equals(reloaded, assigned).Should().BeTrue();
    }

    [Fact]
    public async Task should_apply_the_naming_to_a_bag_without_a_setter()
    {
        await using var connection = await _OpenAsync();
        await using var provider = _Provider(connection, EnumStorageNaming.SamePolicy);
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<WorkDbContext>();
        await db.Database.EnsureCreatedAsync(AbortToken);
        db.Add(new MediaItem { Id = Guid.NewGuid(), ExtraProperties = { ["state"] = WorkItemState.InProgress } });
        await db.SaveChangesAsync(AbortToken);

        await using var command = connection.CreateCommand();
        command.CommandText = """SELECT "ExtraProperties" FROM "MediaItem" """;
        (await command.ExecuteScalarAsync(AbortToken)).Should().Be("""{"state":"in_progress"}""");
    }

    private static File _File(object state) =>
        new()
        {
            Id = "1",
            DisplayName = "a",
            SavedName = "a",
            Url = "a",
            Container = [],
            ContentType = "text/plain",
            UploadedAt = DateTimeOffset.UnixEpoch,
            Length = 1,
            Private = false,
            Metadata = new(StringComparer.Ordinal) { ["state"] = state },
        };

    [Fact]
    public async Task should_apply_the_naming_to_a_headless_context_registered_with_plain_ef()
    {
        await using var connection = await _OpenAsync();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessDbContextServices();
        services.AddHeadlessEnumNaming(JsonNamingPolicy.SnakeCaseLower, EnumStorageNaming.SamePolicy);
        services.AddDbContext<WorkDbContext>(
            (sp, options) => options.UseSqlite(connection).AddDiRegisteredInterceptors(sp)
        );
        await using var provider = services.BuildServiceProvider();

        await _SaveAsync(provider);

        (await _ReadRowAsync(connection))[0].Should().Be("in_progress");
    }

    [Fact]
    public async Task should_apply_the_naming_a_plain_context_passes()
    {
        await using var connection = await _OpenAsync();
        await using var db = new PlainWorkDbContext(
            new DbContextOptionsBuilder<PlainWorkDbContext>().UseSqlite(connection).Options
        );
        await db.Database.EnsureCreatedAsync(AbortToken);
        db.Add(new PlainWork { State = WorkItemState.InProgress });
        await db.SaveChangesAsync(AbortToken);

        await using var command = connection.CreateCommand();
        command.CommandText = """SELECT "State" FROM "PlainWork" """;
        (await command.ExecuteScalarAsync(AbortToken)).Should().Be("in_progress");
    }

    private static async Task<SqliteConnection> _OpenAsync()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(AbortToken);

        return connection;
    }

    private static ServiceProvider _Provider(SqliteConnection connection, EnumStorageNaming? storage)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessDbContext<WorkDbContext>(options => options.UseSqlite(connection));

        // After the context, because the order must not matter.
        if (storage is { } choice)
        {
            services.AddHeadlessEnumNaming(JsonNamingPolicy.SnakeCaseLower, choice);
        }

        return services.BuildServiceProvider();
    }

    private static async Task _SaveAsync(ServiceProvider provider)
    {
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<WorkDbContext>();
        await db.Database.EnsureCreatedAsync(AbortToken);
        db.Add(
            new WorkItem
            {
                Id = Guid.NewGuid(),
                State = WorkItemState.InProgress,
                Optional = WorkItemState.OnHold,
                States = [WorkItemState.InProgress, WorkItemState.Done],
                Access = WorkItemAccess.CanRead | WorkItemAccess.CanWrite,
                Numbered = WorkItemState.InProgress,
                Detail = new WorkItemDetail { State = WorkItemState.InProgress },
                Kind = EnumStorageNaming.SamePolicy,
                ExtraProperties = new ExtraProperties { ["state"] = WorkItemState.InProgress },
                Owned = new WorkItemOwned { State = WorkItemState.InProgress },
                Document = new WorkItemDocument
                {
                    State = WorkItemState.InProgress,
                    Lines = [new WorkItemDetail { State = WorkItemState.InProgress }],
                },
            }
        );
        await db.SaveChangesAsync(AbortToken);
    }

    private static async Task _ShouldReadBackAsync(ServiceProvider provider)
    {
        await using var scope = provider.CreateAsyncScope();
        var item = await scope
            .ServiceProvider.GetRequiredService<WorkDbContext>()
            .Set<WorkItem>()
            .SingleAsync(AbortToken);

        item.State.Should().Be(WorkItemState.InProgress);
        item.Optional.Should().Be(WorkItemState.OnHold);
        item.States.Should().Equal(WorkItemState.InProgress, WorkItemState.Done);
        item.Access.Should().Be(WorkItemAccess.CanRead | WorkItemAccess.CanWrite);
        item.Numbered.Should().Be(WorkItemState.InProgress);
        item.Detail.State.Should().Be(WorkItemState.InProgress);
        item.Kind.Should().Be(EnumStorageNaming.SamePolicy);
        item.Owned.State.Should().Be(WorkItemState.InProgress);
        item.Document.State.Should().Be(WorkItemState.InProgress);
        item.Document.Lines.Should().ContainSingle(x => x.State == WorkItemState.InProgress);
        item.Rank.Should().Be(WorkItemRank.TopRank);
    }

    private static async Task<string[]> _ReadRowAsync(SqliteConnection connection)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = _Columns;
        await using var reader = await command.ExecuteReaderAsync(AbortToken);
        (await reader.ReadAsync(AbortToken)).Should().BeTrue();

        return [.. Enumerable.Range(0, reader.FieldCount).Select(x => reader.GetString(x))];
    }

    public enum WorkItemState
    {
        Done = 0,
        InProgress = 1,
        OnHold = 2,
    }

    // No zero member and a database default, where EF Core compares the property with a value the enum does not declare.
#pragma warning disable CA1008 // Deliberate: the case under test is an enum with no zero member, as many application enums start at 1.
    public enum WorkItemRank
    {
        LowRank = 1,
        TopRank = 2,
    }
#pragma warning restore CA1008

    [Flags]
    public enum WorkItemAccess
    {
        None = 0,
        CanRead = 1,
        CanWrite = 2,
    }

    public sealed class WorkItemDetail
    {
        public WorkItemState State { get; set; }
    }

    public sealed class WorkItemOwned
    {
        public WorkItemState State { get; set; }
    }

    public sealed class WorkItemDocument
    {
        public WorkItemState State { get; set; }

        public EnumStorageNaming Kind { get; set; } = EnumStorageNaming.SamePolicy;

        public List<WorkItemDetail> Lines { get; set; } = [];
    }

    public sealed class WorkItem : Entity<Guid>, IHasExtraProperties
    {
        public WorkItemState State { get; set; }

        public WorkItemState? Optional { get; set; }

        public List<WorkItemState> States { get; set; } = [];

        public WorkItemAccess Access { get; set; }

        public WorkItemState Numbered { get; set; }

        public WorkItemDetail Detail { get; set; } = new();

        public EnumStorageNaming Kind { get; set; }

        public ExtraProperties ExtraProperties { get; init; } = [];

        public WorkItemOwned Owned { get; set; } = new();

        public WorkItemDocument Document { get; set; } = new();

        public WorkItemRank Rank { get; set; } = WorkItemRank.TopRank;
    }

    public sealed class MediaItem : Entity<Guid>, IHasExtraProperties
    {
        public ExtraProperties ExtraProperties { get; } = [];

        public File? File { get; set; }
    }

    public sealed class WorkDbContext(DbContextOptions<WorkDbContext> options) : HeadlessDbContext(options)
    {
        public override string DefaultSchema => "";

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<MediaItem>();
            modelBuilder.Entity<WorkItem>(item =>
            {
                item.Property(x => x.Numbered).HasConversion<int>();
                item.Property(x => x.Rank).HasDefaultValue(WorkItemRank.LowRank);
                item.ComplexProperty(x => x.Detail);
                item.ComplexProperty(x => x.Document, document => document.ToJson());
                item.OwnsOne(x => x.Owned, owned => owned.ToJson());
            });
        }
    }

    public sealed class PlainWork
    {
        public Guid Id { get; set; }

        public WorkItemState State { get; set; }
    }

    public sealed class PlainWorkDbContext(DbContextOptions<PlainWorkDbContext> options) : DbContext(options)
    {
        private static readonly EnumNaming _Naming = new(JsonNamingPolicy.SnakeCaseLower, EnumStorageNaming.SamePolicy);

        protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
        {
            configurationBuilder.AddBuildingBlocksPrimitivesConvertersMappings(_Naming);
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<PlainWork>();
        }
    }
}
