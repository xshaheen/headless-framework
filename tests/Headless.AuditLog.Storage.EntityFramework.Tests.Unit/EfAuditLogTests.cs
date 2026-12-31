// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.AuditLog;
using Headless.Context;
using Headless.MultiTenancy;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

public sealed class EfAuditLogTests : TestBase
{
    private static readonly DateTimeOffset _Timestamp = new(2024, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private static EfAuditLog<AuditStoreDbContext> _CreateSut(
        AuditStoreDbContext db,
        IOptions<AuditLogOptions>? options = null,
        IAuditClientInfoProvider? clientInfo = null,
        IEnumerable<IAuditLogEntryEnricher>? enrichers = null
    )
    {
        var currentUser = Substitute.For<ICurrentUser>();
        var currentTenant = Substitute.For<ICurrentTenant>();
        var correlationIdProvider = Substitute.For<ICorrelationIdProvider>();
        var timeProvider = new FakeTimeProvider(_Timestamp);

        return new EfAuditLog<AuditStoreDbContext>(
            db,
            Substitute.For<IDbContextFactory<AuditStoreDbContext>>(),
            currentUser,
            currentTenant,
            correlationIdProvider,
            timeProvider,
            options ?? Options.Create(new AuditLogOptions()),
            enrichers ?? [],
            TestAuditLogMetrics.CommittedRows(),
            clientInfo
        );
    }

    [Fact]
    public async Task should_fill_client_info_from_provider_when_request_leaves_it_null()
    {
        // given
        var (db, conn) = AuditStoreDbContext.Create();
        await using (conn)
        await using (db)
        {
            var clientInfo = Substitute.For<IAuditClientInfoProvider>();
            clientInfo.IpAddress.Returns("203.0.113.7");
            clientInfo.UserAgent.Returns("agent/1.0");
            var sut = _CreateSut(db, clientInfo: clientInfo);

            // when
            await sut.LogAsync(new() { Action = "pii.revealed" }, cancellationToken: AbortToken);

            // then
            var entry = db.ChangeTracker.Entries<AuditLogEntry>().Single().Entity;
            entry.IpAddress.Should().Be("203.0.113.7");
            entry.UserAgent.Should().Be("agent/1.0");
        }
    }

    [Fact]
    public async Task should_keep_request_client_info_and_truncate_it_to_column_limits()
    {
        // given
        var (db, conn) = AuditStoreDbContext.Create();
        await using (conn)
        await using (db)
        {
            var clientInfo = Substitute.For<IAuditClientInfoProvider>();
            clientInfo.IpAddress.Returns("203.0.113.7");
            clientInfo.UserAgent.Returns("agent/1.0");
            var sut = _CreateSut(db, clientInfo: clientInfo);
            var longAgent = new string('a', 600);

            // when
            await sut.LogAsync(
                new()
                {
                    Action = "pii.revealed",
                    IpAddress = "2001:db8::1",
                    UserAgent = longAgent,
                },
                cancellationToken: AbortToken
            );

            // then
            var entry = db.ChangeTracker.Entries<AuditLogEntry>().Single().Entity;
            entry.IpAddress.Should().Be("2001:db8::1");
            entry.UserAgent.Should().Be(longAgent[..512]);
        }
    }

    [Fact]
    public async Task should_leave_client_info_null_without_provider_or_request_value()
    {
        // given
        var (db, conn) = AuditStoreDbContext.Create();
        await using (conn)
        await using (db)
        {
            var sut = _CreateSut(db);

            // when
            await sut.LogAsync(new() { Action = "pii.revealed" }, cancellationToken: AbortToken);

            // then
            var entry = db.ChangeTracker.Entries<AuditLogEntry>().Single().Entity;
            entry.IpAddress.Should().BeNull();
            entry.UserAgent.Should().BeNull();
        }
    }

    [Fact]
    public async Task should_throw_operation_canceled_before_reading_options_when_token_is_pre_canceled()
    {
        // given - options that blow up if the IsEnabled check runs before the cancellation check
        var (db, conn) = AuditStoreDbContext.Create();
        await using (conn)
        await using (db)
        {
            var options = Substitute.For<IOptions<AuditLogOptions>>();
            options.Value.Returns(_ => throw new InvalidOperationException("IsEnabled was read before cancellation"));
            var sut = _CreateSut(db, options);

            using var cts = new CancellationTokenSource();
            await cts.CancelAsync();

            // when
            var act = () => sut.LogAsync(new() { Action = "user.login" }, cancellationToken: cts.Token);

            // then - cancellation wins over the IsEnabled short-circuit and nothing is tracked
            await act.Should().ThrowAsync<OperationCanceledException>();
            db.ChangeTracker.Entries<AuditLogEntry>().Should().BeEmpty();
        }
    }

    [Fact]
    public async Task should_not_track_any_entry_when_audit_logging_is_disabled()
    {
        // given
        var (db, conn) = AuditStoreDbContext.Create();
        await using (conn)
        await using (db)
        {
            var sut = _CreateSut(db, Options.Create(new AuditLogOptions { IsEnabled = false }));

            // when
            await sut.LogAsync(new() { Action = "user.login" }, cancellationToken: AbortToken);

            // then
            db.ChangeTracker.Entries<AuditLogEntry>().Should().BeEmpty();
        }
    }

    [Fact]
    public async Task should_reject_null_read_query()
    {
        // given
        var dbFactory = Substitute.For<IDbContextFactory<AuditStoreDbContext>>();
        var sut = new EfReadAuditLog<AuditStoreDbContext>(dbFactory);

        // when
        var act = () => sut.QueryAsync(null!, cancellationToken: AbortToken);

        // then
        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MaxValue)]
    public async Task should_reject_out_of_range_read_query_size(int size)
    {
        // given
        var dbFactory = Substitute.For<IDbContextFactory<AuditStoreDbContext>>();
        var sut = new EfReadAuditLog<AuditStoreDbContext>(dbFactory);

        // when
        var act = () => sut.QueryAsync(new() { Size = size }, cancellationToken: AbortToken);

        // then
        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-token")]
    [InlineData("AgAAAAAAAAAAAAAAAAAAAAA")] // unknown version byte
    [InlineData("AQAAAAAAAAAAAAAAAAAAAAAAAA")] // one byte too long
    public async Task should_reject_malformed_continuation_token(string token)
    {
        // given
        var dbFactory = Substitute.For<IDbContextFactory<AuditStoreDbContext>>();
        var sut = new EfReadAuditLog<AuditStoreDbContext>(dbFactory);

        // when
        var act = () => sut.QueryAsync(new() { ContinuationToken = token }, cancellationToken: AbortToken);

        // then
        await act.Should().ThrowAsync<ArgumentException>().WithParameterName("query");
        await dbFactory.DidNotReceive().CreateDbContextAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_reject_read_query_with_both_action_and_action_prefix()
    {
        // given
        var dbFactory = Substitute.For<IDbContextFactory<AuditStoreDbContext>>();
        var sut = new EfReadAuditLog<AuditStoreDbContext>(dbFactory);

        // when
        var act = () =>
            sut.QueryAsync(new() { Action = "order.created", ActionPrefix = "order." }, cancellationToken: AbortToken);

        // then
        await act.Should().ThrowAsync<ArgumentException>().WithParameterName("query");
        await dbFactory.DidNotReceive().CreateDbContextAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_reject_read_query_with_empty_action_prefix()
    {
        // given
        var dbFactory = Substitute.For<IDbContextFactory<AuditStoreDbContext>>();
        var sut = new EfReadAuditLog<AuditStoreDbContext>(dbFactory);

        // when
        var act = () => sut.QueryAsync(new() { ActionPrefix = "" }, cancellationToken: AbortToken);

        // then
        await act.Should().ThrowAsync<ArgumentException>().WithParameterName("query");
        await dbFactory.DidNotReceive().CreateDbContextAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_reject_undefined_read_query_direction()
    {
        // given
        var dbFactory = Substitute.For<IDbContextFactory<AuditStoreDbContext>>();
        var sut = new EfReadAuditLog<AuditStoreDbContext>(dbFactory);

        // when
        var act = () => sut.QueryAsync(new() { Direction = (AuditLogSortDirection)7 }, cancellationToken: AbortToken);

        // then
        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task should_truncate_over_limit_fields_when_logging_explicit_event()
    {
        // given - values longer than the AuditLogFieldLimits column limits
        // (Action=256, EntityType=512, EntityId=256, ErrorCode=256)
        var (db, conn) = AuditStoreDbContext.Create();
        await using (conn)
        await using (db)
        {
            var sut = _CreateSut(db);

            var action = new string('a', 300);
            var entityType = new string('b', 600);
            var entityId = new string('c', 300);
            var errorCode = new string('d', 300);

            // when
            await sut.LogAsync(
                new()
                {
                    Action = action,
                    EntityType = entityType,
                    EntityId = entityId,
                    Success = false,
                    ErrorCode = errorCode,
                },
                cancellationToken: AbortToken
            );

            // then - the tracked entity holds the truncated values so inserts cannot exceed column DDL
            var entity = db.ChangeTracker.Entries<AuditLogEntry>().Should().ContainSingle().Which.Entity;
            entity.Action.Should().Be(action[..256]);
            entity.EntityType.Should().Be(entityType[..512]);
            entity.EntityId.Should().Be(entityId[..256]);
            entity.ErrorCode.Should().Be(errorCode[..256]);
            entity.Success.Should().BeFalse();
            entity.CreatedAt.Should().Be(_Timestamp.UtcDateTime);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Order")]
    public async Task should_transform_only_matching_json_values_before_enrichment(string? entityType)
    {
        var (db, conn) = AuditStoreDbContext.Create();
        await using var connection = conn;
        await using var context = db;
        var seen = new List<SensitiveValueContext>();
        var options = new AuditLogOptions
        {
            SensitiveDataKeys = { "email" },
            SensitiveDataStrategy = SensitiveDataStrategy.Transform,
            SensitiveValueTransformer = value =>
            {
                seen.Add(value);
                return "masked";
            },
        };
        var sut = _CreateSut(db, Options.Create(options));
        var data = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["Email"] = "original",
            ["emailCount"] = 2,
        };

        await sut.LogAsync(
            new()
            {
                Action = "order.read",
                EntityType = entityType,
                Data = data,
            },
            AbortToken
        );

        var value = seen.Should().ContainSingle().Which;
        value.EntityType.Should().Be(entityType ?? "order.read");
        value.PropertyName.Should().Be("Email");
        value.PropertyClrType.Should().Be<JsonElement>();
        value.Value.Should().BeOfType<JsonElement>().Which.GetString().Should().Be("original");
        data["Email"].Should().Be("original");
        var values = db.ChangeTracker.Entries<AuditLogEntry>().Single().Entity.NewValues!;
        values["Email"].Should().Be("masked");
        values["emailCount"].Should().BeOfType<JsonElement>().Which.GetInt32().Should().Be(2);
    }

    [Fact]
    public async Task should_exclude_sensitive_subtrees_without_mutating_or_retaining_the_input()
    {
        var (db, conn) = AuditStoreDbContext.Create();
        await using var connection = conn;
        await using var context = db;
        var options = new AuditLogOptions
        {
            SensitiveDataKeys = { "contact" },
            SensitiveDataStrategy = SensitiveDataStrategy.Exclude,
        };
        var sut = _CreateSut(db, Options.Create(options));
        var nested = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["Contact"] = new { Email = "private" },
            ["id"] = 7,
        };
        await sut.LogAsync(
            new()
            {
                Action = "order.read",
                Data = new(StringComparer.Ordinal)
                {
                    ["contact"] = null,
                    ["items"] = new[] { nested },
                    ["optional"] = null,
                },
            },
            AbortToken
        );
        nested.Should().ContainKey("Contact");
        nested["id"] = 8;
        nested["contact"] = "late";

        var values = db.ChangeTracker.Entries<AuditLogEntry>().Single().Entity.NewValues;
        JsonSerializer
            .Serialize(values, AuditLogJson.SerializerOptions)
            .Should()
            .Be("""{"items":[{"id":7}],"optional":null}""");
    }

    [Fact]
    public async Task should_leave_no_pending_row_when_the_transformer_throws()
    {
        var (db, conn) = AuditStoreDbContext.Create();
        await using var connection = conn;
        await using var context = db;
        var options = new AuditLogOptions
        {
            SensitiveDataKeys = { "contact" },
            SensitiveDataStrategy = SensitiveDataStrategy.Transform,
            SensitiveValueTransformer = _ => throw new InvalidOperationException("mask failed"),
        };
        var sut = _CreateSut(db, Options.Create(options));

        var log = () =>
            sut.LogAsync(
                new()
                {
                    Action = "order.read",
                    Data = new(StringComparer.Ordinal) { ["customer"] = new { Contact = "private" } },
                },
                AbortToken
            );

        await log.Should().ThrowAsync<InvalidOperationException>().WithMessage("mask failed");
        db.ChangeTracker.Entries<AuditLogEntry>().Should().BeEmpty();
    }

    [Fact]
    public void should_not_include_audit_payload_in_request_string()
    {
        var request = new AuditLogWriteRequest
        {
            Action = "pii.revealed",
            EntityId = "customer-secret",
            Data = new(StringComparer.Ordinal) { ["email"] = "private@example.com" },
            Properties = new Dictionary<string, object?>(StringComparer.Ordinal) { ["reason"] = "internal" },
        };

        request.ToString().Should().Be(nameof(AuditLogWriteRequest));
    }

    [Theory]
    [InlineData(AuditLogSortDirection.NewestFirst, "<=")]
    [InlineData(AuditLogSortDirection.OldestFirst, ">=")]
    public async Task should_emit_leading_created_at_bound_and_page_across_tied_timestamps(
        AuditLogSortDirection direction,
        string expectedLeadingBound
    )
    {
        // given - three rows sharing the exact same CreatedAt plus two at distinct timestamps
        var (seedDb, conn) = AuditStoreDbContext.Create();
        await using var connection = conn;
        await using (seedDb)
        {
            var t1 = new DateTime(2025, 1, 1, 10, 0, 0, DateTimeKind.Utc);
            var t2 = new DateTime(2025, 1, 1, 11, 0, 0, DateTimeKind.Utc);
            var t3 = new DateTime(2025, 1, 1, 12, 0, 0, DateTimeKind.Utc);
            seedDb.AddRange(
                new AuditLogEntry { Action = "a1", CreatedAt = t1 },
                new AuditLogEntry { Action = "a2", CreatedAt = t2 },
                new AuditLogEntry { Action = "a3", CreatedAt = t2 },
                new AuditLogEntry { Action = "a4", CreatedAt = t2 },
                new AuditLogEntry { Action = "a5", CreatedAt = t3 }
            );
            await seedDb.SaveChangesAsync(AbortToken);
        }

        var executedSql = new List<string>();
        var options = new DbContextOptionsBuilder<AuditStoreDbContext>()
            .UseSqlite(connection)
            .LogTo(
                (id, _) => id == Microsoft.EntityFrameworkCore.Diagnostics.RelationalEventId.CommandExecuted,
                eventData =>
                {
                    if (eventData is Microsoft.EntityFrameworkCore.Diagnostics.CommandExecutedEventData cmd)
                    {
                        executedSql.Add(cmd.Command.CommandText);
                    }
                }
            )
            .Options;

        var dbFactory = Substitute.For<IDbContextFactory<AuditStoreDbContext>>();
        dbFactory.CreateDbContextAsync(Arg.Any<CancellationToken>()).Returns(_ => new AuditStoreDbContext(options));
        var sut = new EfReadAuditLog<AuditStoreDbContext>(dbFactory);

        // when - walk all pages of size 2
        var actions = new List<string>();
        string? token = null;

        do
        {
            var page = await sut.QueryAsync(
                new()
                {
                    Size = 2,
                    Direction = direction,
                    ContinuationToken = token,
                },
                AbortToken
            );
            actions.AddRange(page.Items.Select(x => x.Action));
            token = page.ContinuationToken;
        } while (token is not null);

        // then - every row is returned once in exact keyset order and continuation SQL has the leading bound
        string[] expectedOrder =
            direction == AuditLogSortDirection.NewestFirst
                ? ["a5", "a4", "a3", "a2", "a1"]
                : ["a1", "a2", "a3", "a4", "a5"];
        actions.Should().Equal(expectedOrder);
        executedSql.Should().HaveCountGreaterThan(1);
        executedSql[1].Should().Contain($"\"CreatedAt\" {expectedLeadingBound}");
    }

    [Fact]
    public async Task should_save_writer_entry_with_accept_all_changes_false()
    {
        // given
        var (_, conn) = AuditStoreDbContext.Create();
        await using var connection = conn;
        var options = new DbContextOptionsBuilder<RecordingSaveDbContext>().UseSqlite(connection).Options;
        var recordedAcceptAllChanges = new List<bool>();

        var dbFactory = new RecordingSaveDbContextFactory(options, recordedAcceptAllChanges);

        var sut = _CreateWriter(dbFactory);

        // when
        await sut.WriteAsync(new() { Action = "user.login" }, AbortToken);

        // then
        recordedAcceptAllChanges.Should().Equal(false);
        await using var verifyDb = new AuditStoreDbContext(
            new DbContextOptionsBuilder<AuditStoreDbContext>().UseSqlite(connection).Options
        );
        (await verifyDb.Set<AuditLogEntry>().AsNoTracking().SingleAsync(AbortToken)).Action.Should().Be("user.login");
    }

    [Fact]
    public async Task should_store_writer_entry_when_another_connection_is_reading_the_sqlite_file()
    {
        // given
        await using var file = new SqliteFileBeingRead();
        var options = new DbContextOptionsBuilder<AuditStoreDbContext>()
            .UseSqlite(file.ConnectionString)
            .AddInterceptors(file)
            .Options;
        await using var db = new AuditStoreDbContext(options);
        await db.Database.EnsureCreatedAsync(AbortToken);
        var dbFactory = Substitute.For<IDbContextFactory<AuditStoreDbContext>>();
        dbFactory.CreateDbContextAsync(Arg.Any<CancellationToken>()).Returns(_ => new AuditStoreDbContext(options));
        var sut = _CreateWriter(dbFactory);
        await file.StartReadAsync(AbortToken);

        // when
        await sut.WriteAsync(new() { Action = "access.denied" }, AbortToken);

        // then
        var actions = await db.Set<AuditLogEntry>().Select(x => x.Action).ToListAsync(AbortToken);
        actions.Should().Equal("access.denied");
    }

    private static EfAuditLogWriter<TContext> _CreateWriter<TContext>(IDbContextFactory<TContext> dbFactory)
        where TContext : DbContext
    {
        return new EfAuditLogWriter<TContext>(
            dbFactory,
            Substitute.For<ICurrentUser>(),
            Substitute.For<ICurrentTenant>(),
            Substitute.For<ICorrelationIdProvider>(),
            new FakeTimeProvider(_Timestamp),
            Options.Create(new AuditLogOptions()),
            [],
            new AuditLogMetrics(new TestMeterFactory())
        );
    }

    private sealed class RecordingSaveDbContextFactory(
        DbContextOptions<RecordingSaveDbContext> options,
        List<bool> recordedAcceptAllChanges
    ) : IDbContextFactory<RecordingSaveDbContext>
    {
        public RecordingSaveDbContext CreateDbContext() => new(options, recordedAcceptAllChanges);
    }

    private sealed class RecordingSaveDbContext(
        DbContextOptions<RecordingSaveDbContext> options,
        List<bool> recordedAcceptAllChanges
    ) : DbContext(options)
    {
        public override Task<int> SaveChangesAsync(
            bool acceptAllChangesOnSuccess,
            CancellationToken cancellationToken = default
        )
        {
            recordedAcceptAllChanges.Add(acceptAllChangesOnSuccess);
            return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ConfigureHeadlessAuditLog(
                new AuditLogStorageOptions(),
                Headless.Hosting.StorageNamingStyle.PascalCase
            );
            modelBuilder.Entity<AuditLogEntry>().HasKey(e => e.Id);
        }
    }

    private sealed class TestMeterFactory : System.Diagnostics.Metrics.IMeterFactory
    {
        public System.Diagnostics.Metrics.Meter Create(System.Diagnostics.Metrics.MeterOptions options) => new(options);

        public void Dispose() { }
    }
}
