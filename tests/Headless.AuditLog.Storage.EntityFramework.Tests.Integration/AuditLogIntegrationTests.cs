using Headless.AuditLog;
using Headless.Context;
using Headless.EntityFramework;
using Headless.EntityFramework.Testing;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.Extensions.DependencyInjection;
using Tests.Fixture;

namespace Tests;

public sealed class AuditLogIntegrationTests : TestBase
{
    [Fact]
    public async Task created_entity_round_trip()
    {
        // given
        var (sp, conn) = await AuditIntegrationFixture.CreateAsync();
        await using var _ = conn;
        await using var __ = sp;
        await using var scope = sp.CreateAsyncScope();
        await using var db = scope.ServiceProvider.GetRequiredService<AuditTestDbContext>();

        var order = new Order
        {
            Id = Guid.NewGuid(),
            CustomerName = "Alice",
            Email = "alice@example.com",
            Amount = 99.99m,
        };
        db.Orders.Add(order);

        // when
        await db.SaveChangesAsync(AbortToken);
        db.ChangeTracker.Clear();

        // then
        var entries = await db.Set<AuditLogEntry>().ToListAsync(AbortToken);
        entries.Should().ContainSingle();

        var entry = entries[0];
        entry.Action.Should().Be(AuditActionNames.Created);
        entry.ChangeType.Should().Be(AuditChangeType.Created);
        entry.EntityType.Should().Be(typeof(Order).FullName);
        entry.EntityId.Should().Be(order.Id.ToString());
        entry.OldValues.Should().BeNull();
        entry.NewValues.Should().NotBeNull();
        entry.NewValues.Should().ContainKey("CustomerName");
        entry.NewValues.Should().ContainKey("Amount");
        entry.NewValues.Should().ContainKey("IsDeleted");
        entry.UserId.Should().Be(AuditIntegrationFixture.UserId);
        entry.TenantId.Should().Be(AuditIntegrationFixture.TenantId);
        entry.CreatedAt.Should().Be(AuditIntegrationFixture.Now.UtcDateTime);
        entry.CreatedAt.Kind.Should().Be(DateTimeKind.Utc);

        var amount = entry.NewValues["Amount"].Should().BeOfType<JsonElement>().Subject;
        amount.GetDecimal().Should().Be(99.99m);

        var isDeleted = entry.NewValues["IsDeleted"].Should().BeOfType<JsonElement>().Subject;
        isDeleted.GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task save_changes_with_automatic_audit_marks_entity_unchanged_after_save()
    {
        // Regression guard for the AcceptAllChanges branch in CompleteSuccessfulSave when audit
        // entries are present. Existing `created_entity_round_trip` clears the change tracker
        // immediately after saving, so it does not observe post-save EntityState.

        // given
        var (sp, conn) = await AuditIntegrationFixture.CreateAsync();
        await using var _ = conn;
        await using var __ = sp;
        await using var scope = sp.CreateAsyncScope();
        await using var db = scope.ServiceProvider.GetRequiredService<AuditTestDbContext>();

        var order = new Order
        {
            Id = Guid.NewGuid(),
            CustomerName = "Hank",
            Email = "hank@example.com",
            Amount = 1m,
        };
        db.Orders.Add(order);

        // when
        await db.SaveChangesAsync(AbortToken); // default: acceptAllChangesOnSuccess = true

        // then
        db.Entry(order).State.Should().Be(EntityState.Unchanged);
        db.ChangeTracker.Entries<AuditLogEntry>().Should().BeEmpty();
    }

    [Fact]
    public async Task save_changes_false_with_automatic_audit_preserves_entity_state_and_persists_audit_once()
    {
        // given
        var (sp, conn) = await AuditIntegrationFixture.CreateAsync();
        await using var _ = conn;
        await using var __ = sp;
        await using var scope = sp.CreateAsyncScope();
        await using var db = scope.ServiceProvider.GetRequiredService<AuditTestDbContext>();

        var order = new GeneratedOrder { CustomerName = "Generated" };
        db.GeneratedOrders.Add(order);

        // when
        await db.SaveChangesAsync(acceptAllChangesOnSuccess: false, AbortToken);

        // then: until the changes are accepted, EF Core keeps the new key on the entry and leaves the entity alone
        var id = db.Entry(order).Property(x => x.Id).CurrentValue;
        id.Should().BePositive();
        order.Id.Should().Be(0);
        db.Entry(order).State.Should().Be(EntityState.Added);
        db.ChangeTracker.Entries<AuditLogEntry>().Should().BeEmpty();

        var entries = await db.Set<AuditLogEntry>().AsNoTracking().ToListAsync(AbortToken);
        entries.Should().ContainSingle();

        var entry = entries[0];
        entry.Action.Should().Be(AuditActionNames.Created);
        entry.EntityType.Should().Be(typeof(GeneratedOrder).FullName);
        entry.EntityId.Should().Be(id.ToString(CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task sync_save_changes_false_with_automatic_audit_preserves_entity_state_and_persists_audit_once()
    {
        // given
        var (sp, conn) = await AuditIntegrationFixture.CreateAsync();
        await using var _ = conn;
        await using var __ = sp;
        await using var scope = sp.CreateAsyncScope();
        await using var db = scope.ServiceProvider.GetRequiredService<AuditTestDbContext>();

        var order = new GeneratedOrder { CustomerName = "Generated" };
        db.GeneratedOrders.Add(order);

        // when
        db.SaveChanges(acceptAllChangesOnSuccess: false);

        // then: until the changes are accepted, EF Core keeps the new key on the entry and leaves the entity alone
        var id = db.Entry(order).Property(x => x.Id).CurrentValue;
        id.Should().BePositive();
        order.Id.Should().Be(0);
        db.Entry(order).State.Should().Be(EntityState.Added);
        db.ChangeTracker.Entries<AuditLogEntry>().Should().BeEmpty();

        var entries = await db.Set<AuditLogEntry>().AsNoTracking().ToListAsync(AbortToken);
        entries.Should().ContainSingle();

        var entry = entries[0];
        entry.Action.Should().Be(AuditActionNames.Created);
        entry.EntityType.Should().Be(typeof(GeneratedOrder).FullName);
        entry.EntityId.Should().Be(id.ToString(CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task created_entity_with_store_generated_key_persists_real_key_in_new_values()
    {
        // Regression: NewValues used to persist the EF temporary key (e.g. -2147482647) because
        // values were captured before SaveChanges and only EntityId was patched afterwards.

        // given
        var (sp, conn) = await AuditIntegrationFixture.CreateAsync();
        await using var _ = conn;
        await using var __ = sp;
        await using var scope = sp.CreateAsyncScope();
        await using var db = scope.ServiceProvider.GetRequiredService<AuditTestDbContext>();

        var order = new GeneratedOrder { CustomerName = "Generated" };
        db.GeneratedOrders.Add(order);

        // when
        await db.SaveChangesAsync(AbortToken);
        db.ChangeTracker.Clear();

        // then
        var entries = await db.Set<AuditLogEntry>().AsNoTracking().ToListAsync(AbortToken);
        entries.Should().ContainSingle();

        var entry = entries[0];
        entry.EntityId.Should().Be(order.Id.ToString(CultureInfo.InvariantCulture));
        entry.NewValues.Should().ContainKey("Id");
        entry.NewValues!["Id"].Should().BeOfType<JsonElement>().Subject.GetInt32().Should().Be(order.Id);
    }

    [Fact]
    public async Task created_child_with_fk_to_new_parent_persists_real_fk_in_new_values()
    {
        // A child's FK to a just-added parent also carries an EF temporary value at capture time
        // and must resolve to the real parent key post-save.

        // given
        var (sp, conn) = await AuditIntegrationFixture.CreateAsync();
        await using var _ = conn;
        await using var __ = sp;
        await using var scope = sp.CreateAsyncScope();
        await using var db = scope.ServiceProvider.GetRequiredService<AuditTestDbContext>();

        var order = new GeneratedOrder { CustomerName = "Parent" };
        var line = new GeneratedOrderLine { Order = order, Sku = "sku-1" };
        db.GeneratedOrders.Add(order);
        db.GeneratedOrderLines.Add(line);

        // when
        await db.SaveChangesAsync(AbortToken);
        db.ChangeTracker.Clear();

        // then
        var entries = await db.Set<AuditLogEntry>().AsNoTracking().ToListAsync(AbortToken);
        entries.Should().HaveCount(2);

        var lineEntry = entries.Single(e =>
            string.Equals(e.EntityType, typeof(GeneratedOrderLine).FullName, StringComparison.Ordinal)
        );
        lineEntry.EntityId.Should().Be(line.Id.ToString(CultureInfo.InvariantCulture));
        lineEntry.NewValues.Should().ContainKey("GeneratedOrderId");
        lineEntry
            .NewValues!["GeneratedOrderId"]
            .Should()
            .BeOfType<JsonElement>()
            .Subject.GetInt32()
            .Should()
            .Be(order.Id);
    }

    [Theory]
    [InlineData(AuditContextRegistration.PlainEfCore)]
    [InlineData(AuditContextRegistration.Headless)]
    [InlineData(AuditContextRegistration.HeadlessPooled)]
    public async Task audit_written_on_save_reads_back_through_the_store_factory(AuditContextRegistration registration)
    {
        // given — every supported registration: the scoped context writes the audit row in its save pipeline, and the
        // singleton read store creates its own context from the registration's factory.
        var (sp, conn) = await AuditIntegrationFixture.CreateAsync(registration: registration);
        await using var _ = conn;
        await using var __ = sp;
        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AuditTestDbContext>();
        var order = new Order
        {
            Id = Guid.NewGuid(),
            CustomerName = "Alice",
            Email = "alice@example.com",
            Amount = 7m,
        };
        db.Orders.Add(order);

        // when
        await db.SaveChangesAsync(AbortToken);
        var page = await sp.GetRequiredService<IReadAuditLog<AuditTestDbContext>>()
            .QueryAsync(new() { EntityType = typeof(Order).FullName, Size = 10 }, cancellationToken: AbortToken);

        // then
        var entry = page.Items.Should().ContainSingle().Subject;
        entry.EntityId.Should().Be(order.Id.ToString());
        entry.UserId.Should().Be(AuditIntegrationFixture.UserId);
        entry.TenantId.Should().Be(AuditIntegrationFixture.TenantId);
    }

    [Fact]
    public async Task read_audit_log_query_returns_dto_results()
    {
        // given
        var (sp, conn) = await AuditIntegrationFixture.CreateAsync();
        await using var _ = conn;
        await using var __ = sp;
        await using var scope = sp.CreateAsyncScope();
        await using var db = scope.ServiceProvider.GetRequiredService<AuditTestDbContext>();
        var readAuditLog = scope.ServiceProvider.GetRequiredService<IReadAuditLog<AuditTestDbContext>>();

        var order = new Order
        {
            Id = Guid.NewGuid(),
            CustomerName = "Alice",
            Email = "alice@example.com",
            Amount = 12.5m,
        };
        db.Orders.Add(order);
        await db.SaveChangesAsync(AbortToken);

        // when
        var page = await readAuditLog.QueryAsync(
            new()
            {
                Action = AuditActionNames.Created,
                EntityType = typeof(Order).FullName,
                Size = 10,
            },
            cancellationToken: AbortToken
        );
        var entries = page.Items;

        // then
        entries.Should().ContainSingle();
        var entry = entries[0];
        entry.Action.Should().Be(AuditActionNames.Created);
        entry.EntityType.Should().Be(typeof(Order).FullName);
        entry.EntityId.Should().Be(order.Id.ToString());
        entry.NewValues.Should().ContainKey("Amount");
        entry.NewValues!["Amount"].Should().BeOfType<JsonElement>();
    }

    [Fact]
    public async Task read_audit_log_query_orders_newest_entries_first_when_timestamps_match()
    {
        // given
        var (sp, conn) = await AuditIntegrationFixture.CreateAsync();
        await using var _ = conn;
        await using var __ = sp;
        await using var scope = sp.CreateAsyncScope();
        await using var db = scope.ServiceProvider.GetRequiredService<AuditTestDbContext>();
        var readAuditLog = scope.ServiceProvider.GetRequiredService<IReadAuditLog<AuditTestDbContext>>();

        db.Orders.Add(
            new Order
            {
                Id = Guid.NewGuid(),
                CustomerName = "First",
                Email = "first@example.com",
                Amount = 10m,
            }
        );
        await db.SaveChangesAsync(AbortToken);

        db.Orders.Add(
            new Order
            {
                Id = Guid.NewGuid(),
                CustomerName = "Second",
                Email = "second@example.com",
                Amount = 20m,
            }
        );
        await db.SaveChangesAsync(AbortToken);

        // when
        var page = await readAuditLog.QueryAsync(
            new()
            {
                Action = AuditActionNames.Created,
                EntityType = typeof(Order).FullName,
                Size = 2,
            },
            cancellationToken: AbortToken
        );
        var entries = page.Items;

        // then
        entries.Should().HaveCount(2);
        entries[0]
            .NewValues!["CustomerName"]
            .Should()
            .BeOfType<JsonElement>()
            .Subject.GetString()
            .Should()
            .Be("Second");
        entries[1].NewValues!["CustomerName"].Should().BeOfType<JsonElement>().Subject.GetString().Should().Be("First");
    }

    [Fact]
    public async Task updated_entity_round_trip()
    {
        // given
        var (sp, conn) = await AuditIntegrationFixture.CreateAsync();
        await using var _ = conn;
        await using var __ = sp;
        await using var scope = sp.CreateAsyncScope();
        await using var db = scope.ServiceProvider.GetRequiredService<AuditTestDbContext>();

        var order = new Order
        {
            Id = Guid.NewGuid(),
            CustomerName = "Bob",
            Email = "bob@example.com",
            Amount = 50m,
        };
        db.Orders.Add(order);
        await db.SaveChangesAsync(AbortToken);

        // Remove the created audit entry so only the update remains
        await db.Set<AuditLogEntry>().Where(e => e.Action == AuditActionNames.Created).ExecuteDeleteAsync(AbortToken);

        // when
        order.CustomerName = "Robert";
        await db.SaveChangesAsync(AbortToken);

        // then
        var entries = await db.Set<AuditLogEntry>().ToListAsync(AbortToken);
        entries.Should().ContainSingle();

        var entry = entries[0];
        entry.Action.Should().Be(AuditActionNames.Updated);
        entry.ChangeType.Should().Be(AuditChangeType.Updated);
        entry.ChangedFields.Should().Contain("CustomerName");
        entry.OldValues.Should().NotBeNull();
        entry.NewValues.Should().NotBeNull();
    }

    [Fact]
    public async Task deleted_entity_round_trip()
    {
        // given
        var (sp, conn) = await AuditIntegrationFixture.CreateAsync();
        await using var _ = conn;
        await using var __ = sp;
        await using var scope = sp.CreateAsyncScope();
        await using var db = scope.ServiceProvider.GetRequiredService<AuditTestDbContext>();

        var order = new Order
        {
            Id = Guid.NewGuid(),
            CustomerName = "Carol",
            Email = "carol@example.com",
            Amount = 20m,
        };
        db.Orders.Add(order);
        await db.SaveChangesAsync(AbortToken);

        await db.Set<AuditLogEntry>().Where(e => e.Action == AuditActionNames.Created).ExecuteDeleteAsync(AbortToken);

        // when
        db.Orders.Remove(order);
        await db.SaveChangesAsync(AbortToken);

        // then
        var entries = await db.Set<AuditLogEntry>().ToListAsync(AbortToken);
        entries.Should().ContainSingle();

        var entry = entries[0];
        entry.Action.Should().Be(AuditActionNames.Deleted);
        entry.ChangeType.Should().Be(AuditChangeType.Deleted);
        entry.OldValues.Should().NotBeNull();
        entry.NewValues.Should().BeNull();
        entry.OldValues.Should().ContainKey("CustomerName");
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task should_store_the_event_instant_and_apply_explicit_data_policy_before_enrichment(
        bool standalone,
        bool redact
    )
    {
        var enricher = new EventEnricher();
        var (sp, conn) = await AuditIntegrationFixture.CreateAsync(
            configure: options =>
            {
                if (redact)
                {
                    options.SensitiveDataKeys.Add("email");
                }
            },
            configureServices: services => services.AddSingleton<IAuditLogEntryEnricher>(enricher)
        );
        await using var connection = conn;
        await using var provider = sp;
        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AuditTestDbContext>();
        var request = new AuditLogWriteRequest
        {
            Action = "order.imported",
            CreatedAt = new DateTimeOffset(2005, 3, 1, 1, 0, 0, TimeSpan.FromHours(3)),
            Properties = new Dictionary<string, object?>(StringComparer.Ordinal) { ["reason"] = "import" },
            Data = new(StringComparer.Ordinal)
            {
                ["recipients"] = new[] { new { Email = "original", Rank = 2 } },
                ["contact"] = JsonElement.Parse("""{"EMAIL":"original"}"""),
            },
        };

        if (standalone)
        {
            await scope
                .ServiceProvider.GetRequiredService<IAuditLogWriter<AuditTestDbContext>>()
                .WriteAsync(request, AbortToken);
        }
        else
        {
            await scope
                .ServiceProvider.GetRequiredService<IAuditLog<AuditTestDbContext>>()
                .LogAsync(request, AbortToken);
            await db.SaveChangesAsync(AbortToken);
        }

        var expected = redact ? "***" : "original";
        enricher.Reason.Should().Be("import");
        enricher.Email.Should().Be(expected);
        var row = await db.Set<AuditLogEntry>().AsNoTracking().SingleAsync(AbortToken);
        row.CreatedAt.Should().Be(request.CreatedAt.Value.UtcDateTime);
        row.CreatedAt.Kind.Should().Be(DateTimeKind.Utc);
        row.NewValues!.Keys.Should().BeEquivalentTo("recipients", "contact");
        var recipient = row.NewValues["recipients"].Should().BeOfType<JsonElement>().Which[0];
        recipient.GetProperty("Email").GetString().Should().Be(expected);
        recipient.GetProperty("Rank").GetInt32().Should().Be(2);
        row.NewValues["contact"]
            .Should()
            .BeOfType<JsonElement>()
            .Which.GetProperty("EMAIL")
            .GetString()
            .Should()
            .Be(expected);
    }

    private sealed class EventEnricher : IAuditLogEntryEnricher
    {
        public string? Reason { get; private set; }
        public string? Email { get; private set; }

        public void Enrich(EntityEntry<AuditLogEntry> entry)
        {
            Reason = entry.Entity.Properties?.GetValueOrDefault("reason") as string;
            var payload = JsonSerializer.SerializeToElement(entry.Entity.NewValues, AuditLogJson.SerializerOptions);
            Email = payload.GetProperty("recipients")[0].GetProperty(nameof(Email)).GetString();
        }
    }

    [Fact]
    public async Task explicit_audit_log_async_creates_entry()
    {
        // given
        var (sp, conn) = await AuditIntegrationFixture.CreateAsync();
        await using var _ = conn;
        await using var __ = sp;
        await using var scope = sp.CreateAsyncScope();
        await using var db = scope.ServiceProvider.GetRequiredService<AuditTestDbContext>();
        var auditLog = scope.ServiceProvider.GetRequiredService<IAuditLog<AuditTestDbContext>>();

        // when
        await auditLog.LogAsync(
            new()
            {
                Action = "pii.revealed",
                EntityType = "User",
                EntityId = "user-999",
            },
            cancellationToken: AbortToken
        );
        await db.SaveChangesAsync(AbortToken);

        // then
        var entries = await db.Set<AuditLogEntry>().ToListAsync(AbortToken);
        entries.Should().ContainSingle();

        var entry = entries[0];
        entry.Action.Should().Be("pii.revealed");
        entry.ChangeType.Should().BeNull();
        entry.EntityType.Should().Be("User");
        entry.EntityId.Should().Be("user-999");
        entry.Success.Should().BeTrue();
    }

    [Fact]
    public async Task save_changes_preserves_explicit_audit_entries_when_automatic_audit_is_present()
    {
        // given
        var (sp, conn) = await AuditIntegrationFixture.CreateAsync();
        await using var _ = conn;
        await using var __ = sp;
        await using var scope = sp.CreateAsyncScope();
        await using var db = scope.ServiceProvider.GetRequiredService<AuditTestDbContext>();
        var auditLog = scope.ServiceProvider.GetRequiredService<IAuditLog<AuditTestDbContext>>();
        var order = new Order
        {
            Id = Guid.NewGuid(),
            CustomerName = "Heidi",
            Email = "heidi@example.com",
            Amount = 42m,
        };

        await auditLog.LogAsync(
            new()
            {
                Action = "pii.revealed",
                EntityType = "User",
                EntityId = "user-999",
            },
            cancellationToken: AbortToken
        );
        db.Orders.Add(order);

        // when
        await db.SaveChangesAsync(AbortToken);
        db.ChangeTracker.Clear();

        // then
        var entries = await db.Set<AuditLogEntry>().AsNoTracking().ToListAsync(AbortToken);

        entries.Should().HaveCount(2);

        entries
            .Should()
            .ContainSingle(e =>
                string.Equals(e.Action, "pii.revealed", StringComparison.Ordinal)
                && string.Equals(e.EntityType, "User", StringComparison.Ordinal)
                && string.Equals(e.EntityId, "user-999", StringComparison.Ordinal)
            );

        entries
            .Should()
            .ContainSingle(e =>
                string.Equals(e.Action, AuditActionNames.Created, StringComparison.Ordinal)
                && string.Equals(e.EntityType, typeof(Order).FullName, StringComparison.Ordinal)
            );
    }

    [Fact]
    public async Task sensitive_property_redacted_in_stored_entry()
    {
        // given
        var (sp, conn) = await AuditIntegrationFixture.CreateAsync();
        await using var _ = conn;
        await using var __ = sp;
        await using var scope = sp.CreateAsyncScope();
        await using var db = scope.ServiceProvider.GetRequiredService<AuditTestDbContext>();

        var order = new Order
        {
            Id = Guid.NewGuid(),
            CustomerName = "Dave",
            Email = "dave@secret.com",
            Amount = 10m,
        };
        db.Orders.Add(order);

        // when
        await db.SaveChangesAsync(AbortToken);

        // then
        var entries = await db.Set<AuditLogEntry>().ToListAsync(AbortToken);
        entries.Should().ContainSingle();

        var entry = entries[0];
        entry.NewValues.Should().ContainKey("Email");
        var email = entry.NewValues!["Email"].Should().BeOfType<JsonElement>().Subject;
        email.GetString().Should().Be("***");
    }

    [Fact]
    public async Task save_changes_discards_audit_entries_when_publish_throws()
    {
        // Regression guard for the catch-time discard path in the save runtime: once audit
        // entries have been persisted, any later failure (e.g. enqueue) must discard tracking for
        // the audit entities so the change tracker no longer reports them as Added.

        // given
        var (sp, conn) = await AuditIntegrationFixture.CreateAsync<ThrowingPublishAuditTestDbContext>(
            configure: null,
            configureServices: services =>
                services.AddScoped<IHeadlessOutboxDispatcher, ThrowingHeadlessMessageDispatcher>()
        );
        await using var _ = conn;
        await using var __ = sp;
        await using var scope = sp.CreateAsyncScope();
        await using var db = scope.ServiceProvider.GetRequiredService<ThrowingPublishAuditTestDbContext>();

        var order = new EmittingOrder { Id = Guid.NewGuid(), Name = "emits" };
        order.Emit(new TestDistributedMessage(Guid.NewGuid().ToString("N")));
        db.EmittingOrders.Add(order);

        // when & then
        var act = async () => await db.SaveChangesAsync(AbortToken);
        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage(
            ThrowingPublishAuditTestDbContext.PublishFailureMessage
        );

        db.ChangeTracker.Entries<AuditLogEntry>().Should().NotContain(e => e.State == EntityState.Added);
    }

    [Fact]
    public async Task save_changes_discards_audit_entries_when_audit_commit_throws()
    {
        // Regression guard for failure inside HeadlessAuditPersistence before it returns handles
        // to the outer save pipeline catch block.

        // given
        var interceptor = _FailFirstAuditSave();
        var (sp, conn) = await AuditIntegrationFixture.CreateAsync(configure: null, configureDbContext: builder =>
            builder.AddInterceptors(interceptor)
        );
        await using var _ = conn;
        await using var __ = sp;
        await using var scope = sp.CreateAsyncScope();
        await using var db = scope.ServiceProvider.GetRequiredService<AuditTestDbContext>();

        db.Orders.Add(
            new Order
            {
                Id = Guid.NewGuid(),
                CustomerName = "Grace",
                Email = "grace@example.com",
                Amount = 11m,
            }
        );

        // when & then
        var act = async () => await db.SaveChangesAsync(AbortToken);
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("Simulated audit save failure.");

        db.ChangeTracker.Entries<AuditLogEntry>().Should().NotContain(e => e.State == EntityState.Added);
    }

    [Fact]
    public async Task sync_save_changes_discards_audit_entries_when_audit_commit_throws()
    {
        // Sync mirror of save_changes_discards_audit_entries_when_audit_commit_throws.

        // given
        var interceptor = _FailFirstAuditSave();
        var (sp, conn) = await AuditIntegrationFixture.CreateAsync(configure: null, configureDbContext: builder =>
            builder.AddInterceptors(interceptor)
        );
        await using var _ = conn;
        await using var __ = sp;
        await using var scope = sp.CreateAsyncScope();
        await using var db = scope.ServiceProvider.GetRequiredService<AuditTestDbContext>();

        db.Orders.Add(
            new Order
            {
                Id = Guid.NewGuid(),
                CustomerName = "Grace",
                Email = "grace@example.com",
                Amount = 11m,
            }
        );

        // when & then
        var act = () => db.SaveChanges();
        act.Should().Throw<InvalidOperationException>().WithMessage("Simulated audit save failure.");

        db.ChangeTracker.Entries<AuditLogEntry>().Should().NotContain(e => e.State == EntityState.Added);
    }

    [Fact]
    public async Task change_capture_and_explicit_log_record_the_registered_client_info()
    {
        // given
        var clientInfo = Substitute.For<IAuditClientInfoProvider>();
        clientInfo.IpAddress.Returns("203.0.113.7");
        clientInfo.UserAgent.Returns("agent/1.0");

        var (sp, conn) = await AuditIntegrationFixture.CreateAsync(configure: null, configureServices: services =>
            services.AddSingleton(clientInfo)
        );
        await using var _ = conn;
        await using var __ = sp;
        await using var scope = sp.CreateAsyncScope();
        await using var db = scope.ServiceProvider.GetRequiredService<AuditTestDbContext>();
        var auditLog = scope.ServiceProvider.GetRequiredService<IAuditLog<AuditTestDbContext>>();

        db.Orders.Add(
            new Order
            {
                Id = Guid.NewGuid(),
                CustomerName = "Heidi",
                Email = "heidi@example.com",
                Amount = 3m,
            }
        );
        await auditLog.LogAsync(new AuditLogWriteRequest { Action = "pii.revealed" }, AbortToken);

        // when
        await db.SaveChangesAsync(AbortToken);
        db.ChangeTracker.Clear();

        // then
        var entries = await db.Set<AuditLogEntry>().AsNoTracking().ToListAsync(AbortToken);
        entries.Select(e => e.Action).Should().BeEquivalentTo(AuditActionNames.Created, "pii.revealed");
        entries
            .Should()
            .AllSatisfy(e =>
            {
                e.IpAddress.Should().Be("203.0.113.7");
                e.UserAgent.Should().Be("agent/1.0");
            });
    }

    [Fact]
    public async Task save_changes_succeeds_when_audit_capture_throws()
    {
        // Regression guard for CaptureEntries' swallow-and-warn contract: a buggy IAuditChangeCapture
        // must not abort the entity save; the audit table simply receives no entry for that batch.

        // given
        var throwingCapture = Substitute.For<IAuditChangeCapture>();
        throwingCapture
            .CaptureChanges(Arg.Any<IEnumerable<object>>(), Arg.Any<AuditCaptureContext>())
            .Returns(_ => throw new InvalidOperationException("Simulated capture failure."));

        var (sp, conn) = await AuditIntegrationFixture.CreateAsync(configure: null, configureServices: services =>
        {
            services.Unregister<IAuditChangeCapture>();
            services.AddSingleton(throwingCapture);
        });
        await using var _ = conn;
        await using var __ = sp;
        await using var scope = sp.CreateAsyncScope();
        await using var db = scope.ServiceProvider.GetRequiredService<AuditTestDbContext>();

        var order = new Order
        {
            Id = Guid.NewGuid(),
            CustomerName = "Frank",
            Email = "frank@example.com",
            Amount = 7m,
        };
        db.Orders.Add(order);

        // when
        var saved = await db.SaveChangesAsync(AbortToken);

        // then
        saved.Should().BePositive();
        var auditCount = await db.Set<AuditLogEntry>().AsNoTracking().CountAsync(AbortToken);
        auditCount.Should().Be(0);
    }

    [Fact]
    public async Task save_changes_succeeds_when_reading_the_audit_actor_throws()
    {
        // The actor is part of the capture, so a current user that throws falls under the same continue-on-failure
        // contract as a throwing capture: the entity is saved without its audit row.

        // given
        var throwingUser = Substitute.For<ICurrentUser>();
        throwingUser.UserId.Returns(_ => throw new InvalidOperationException("Simulated claim failure."));

        var (sp, conn) = await AuditIntegrationFixture.CreateAsync(configure: null, configureServices: services =>
        {
            services.Unregister<ICurrentUser>();
            services.AddSingleton(throwingUser);
        });
        await using var _ = conn;
        await using var __ = sp;
        await using var scope = sp.CreateAsyncScope();
        await using var db = scope.ServiceProvider.GetRequiredService<AuditTestDbContext>();

        var order = new Order
        {
            Id = Guid.NewGuid(),
            CustomerName = "Grace",
            Email = "grace@example.com",
            Amount = 8m,
        };
        db.Orders.Add(order);

        // when
        var saved = await db.SaveChangesAsync(AbortToken);

        // then
        saved.Should().BePositive();
        (await db.Set<AuditLogEntry>().AsNoTracking().CountAsync(AbortToken)).Should().Be(0);
    }

    [Fact]
    public async Task audit_disabled_produces_no_entries()
    {
        // given
        var (sp, conn) = await AuditIntegrationFixture.CreateAsync(opts => opts.IsEnabled = false);
        await using var _ = conn;
        await using var __ = sp;
        await using var scope = sp.CreateAsyncScope();
        await using var db = scope.ServiceProvider.GetRequiredService<AuditTestDbContext>();

        var order = new Order
        {
            Id = Guid.NewGuid(),
            CustomerName = "Eve",
            Email = "eve@example.com",
            Amount = 5m,
        };
        db.Orders.Add(order);

        // when
        await db.SaveChangesAsync(AbortToken);

        // then
        var count = await db.Set<AuditLogEntry>().CountAsync(AbortToken);
        count.Should().Be(0);
    }

    // Fails the first save that carries a pending audit row, before it reaches the database.
    private static SaveChangesFailureInterceptor<AuditLogEntry> _FailFirstAuditSave()
    {
        return new SaveChangesFailureInterceptor<AuditLogEntry>(
            static _ => new InvalidOperationException("Simulated audit save failure."),
            static entry => entry.State == EntityState.Added
        );
    }
}
