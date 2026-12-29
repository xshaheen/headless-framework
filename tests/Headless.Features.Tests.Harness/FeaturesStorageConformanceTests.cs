// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using System.Transactions;
using Headless;
using Headless.Caching;
using Headless.Features;
using Headless.Hosting;
using Headless.Hosting.Schema;
using Headless.Primitives;
using Headless.Serializer;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Tests;

/// <summary>
/// Storage behavior every raw-ADO features provider must share: schema initialization, value and definition
/// round-trip, name-filtered reads, atomic value batches, and concurrent first writes of one name. Backend-specific
/// behavior (index repair, chunk sizes, NULL provider-key uniqueness, chunked deletes) stays in each provider's
/// integration project.
/// </summary>
public abstract class FeaturesStorageConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : IFeaturesStorageFixture
{
    private const string _Schema = "features_conformance";

    [Fact]
    public async Task should_add_only_the_lock_table_to_a_database_an_earlier_release_provisioned()
    {
        // given a database without the lock table step, which holds a value the earlier release wrote
        await fixture.DropSchemaAsync(_Schema, AbortToken);
        using var host = fixture.CreateHost(_Schema);
        var current = host.Services.GetRequiredService<SchemaContribution>();
        Assert.SkipUnless(
            current.Steps.Count > 1,
            "Single-step initial schema has no earlier release steps to upgrade from."
        );
        var scopesIndex = current
            .Steps.Select((step, index) => (step, index))
            .Single(x => x.step.Description.Contains("scope lock table", StringComparison.Ordinal))
            .index;
        var expectedSteps = current.Steps.Skip(scopesIndex).ToList();
        var earlier = new SchemaContribution(
            current.Feature,
            current.Dialect,
            current.CreateConnection,
            current.Schema,
            [.. current.Steps.Take(scopesIndex)],
            hostStateTables: current.HostStateTables,
            objects: [.. current.Objects.Take(current.Objects.Count - 1)]
        );
        await new SchemaRunner([earlier]).ApplyAsync(AbortToken);
        var (table, columns) =
            fixture.NamingStyle == StorageNamingStyle.SnakeCase
                ? ("feature_values", "id, name, value, provider_name, provider_key, created_at")
                : ("FeatureValues", "Id, Name, Value, ProviderName, ProviderKey, CreatedAt");
        await using var connection = fixture.CreateConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await using var command = connection.CreateCommand();
#pragma warning disable CA2100 // Test SQL over constants.
        command.CommandText =
            $"INSERT INTO {_Schema}.{table} ({columns}) VALUES ('{Guid.NewGuid()}', 'Kept', 'old', 'Tenant', 't1', '2026-01-01T00:00:00+00:00')";
#pragma warning restore CA2100
        await command.ExecuteNonQueryAsync(AbortToken);

        // when
        var provisioned = await new SchemaRunner([current]).ApplyAsync(AbortToken);

        // then the value is still there, and its scope can be written although no lock row existed for it
        provisioned.Mismatches.Should().BeEmpty();
        provisioned
            .AppliedSteps.Should()
            .Equal(expectedSteps.Select(s => new SchemaAppliedStep(_Schema, current.Feature, s.Version)));
        var repository = host.Services.GetRequiredService<IFeatureValueRecordRepository>();
        await repository.InsertAsync(
            new FeatureValueRecord(Guid.NewGuid(), "Added", "new", "Tenant", "t1"),
            AbortToken
        );
        (await repository.GetListAsync("Tenant", "t1", AbortToken))
            .Select(x => (x.Name, x.Value))
            .Should()
            .BeEquivalentTo([("Kept", "old"), ("Added", "new")]);
    }

    [Fact]
    public async Task should_create_the_scope_table_under_its_configured_name()
    {
        // given
        await fixture.DropSchemaAsync(_Schema, AbortToken);
        using var host = fixture.CreateHost(_Schema, configureServices: services =>
            services.Configure<FeaturesStorageOptions>(x => x.FeatureValueScopesTableName = "my_scopes")
        );

        // when
        await host.StartAsync(AbortToken);
        var repository = host.Services.GetRequiredService<IFeatureValueRecordRepository>();
        await repository.InsertAsync(
            new FeatureValueRecord(Guid.NewGuid(), "Reports", "true", "Edition", "pro"),
            AbortToken
        );

        // then
        var defaultName = new FeaturesStorageOptions().ResolveFeatureValueScopesTableName(fixture.NamingStyle);
        (await fixture.TableExistsAsync(_Schema, "my_scopes", AbortToken)).Should().BeTrue();
        (await fixture.TableExistsAsync(_Schema, defaultName, AbortToken)).Should().BeFalse();
    }

    [Fact]
    public async Task should_initialize_tables_and_round_trip_feature_value_and_definition()
    {
        // given
        await fixture.DropSchemaAsync(_Schema, AbortToken);
        using var host = fixture.CreateHost(_Schema);

        // when
        await host.StartAsync(AbortToken);
        var valueRepository = host.Services.GetRequiredService<IFeatureValueRecordRepository>();
        var definitionRepository = host.Services.GetRequiredService<IFeatureDefinitionRecordRepository>();
        var record = new FeatureValueRecord(Guid.NewGuid(), "Checkout.Enabled", "true", "Edition", "pro");
        var group = new FeatureGroupDefinitionRecord(Guid.NewGuid(), "Checkout", "Checkout");
        var feature = new FeatureDefinitionRecord(
            Guid.NewGuid(),
            "Checkout",
            "Checkout.Enabled",
            null,
            "Checkout enabled"
        );

        await valueRepository.InsertAsync(record, AbortToken);
        await definitionRepository.SaveAsync([group], [], [], [feature], [], [], AbortToken);
        var stored = await valueRepository.FindAsync("Checkout.Enabled", "Edition", "pro", AbortToken);
        var storedGroups = await definitionRepository.GetGroupsListAsync(AbortToken);
        var storedFeatures = await definitionRepository.GetFeaturesListAsync(AbortToken);

        // then
        var names = new FeaturesStorageOptions();
        (await fixture.TableExistsAsync(_Schema, names.ResolveFeatureValuesTableName(fixture.NamingStyle), AbortToken))
            .Should()
            .BeTrue();
        (
            await fixture.TableExistsAsync(
                _Schema,
                names.ResolveFeatureDefinitionsTableName(fixture.NamingStyle),
                AbortToken
            )
        )
            .Should()
            .BeTrue();
        (
            await fixture.TableExistsAsync(
                _Schema,
                names.ResolveFeatureGroupDefinitionsTableName(fixture.NamingStyle),
                AbortToken
            )
        )
            .Should()
            .BeTrue();
        stored.Should().NotBeNull();
        stored!.Value.Should().Be("true");
        storedGroups.Should().ContainSingle(x => x.Name == "Checkout");
        storedFeatures.Should().ContainSingle(x => x.Name == "Checkout.Enabled");
    }

    [Fact]
    public async Task should_keep_every_write_when_a_callers_transaction_scope_rolls_back()
    {
        // given
        await fixture.DropSchemaAsync(_Schema, AbortToken);
        using var host = fixture.CreateHost(_Schema);
        await host.StartAsync(AbortToken);
        var values = host.Services.GetRequiredService<IFeatureValueRecordRepository>();
        var definitions = host.Services.GetRequiredService<IFeatureDefinitionRecordRepository>();
        var inserted = new FeatureValueRecord(Guid.NewGuid(), "Checkout.Enabled", "true", "Edition", "pro");
        var versioned = new FeatureValueRecord(Guid.NewGuid(), "Checkout.Limit", "10", "Edition", "pro");
        var group = new FeatureGroupDefinitionRecord(Guid.NewGuid(), "Checkout", "Checkout");
        var feature = new FeatureDefinitionRecord(Guid.NewGuid(), "Checkout", "Checkout.Enabled", null, "Enabled");

        // when
        using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            await values.InsertAsync(inserted, AbortToken);
            var read = await values.GetListAsync(["Checkout.Limit"], "Edition", "pro", AbortToken);
            var version = FeatureValueVersion.Compute("Edition", "pro", ["Checkout.Limit"], read);
            await values.SaveIfVersionAsync(
                ["Checkout.Limit"],
                "Edition",
                "pro",
                version,
                [versioned],
                [],
                [],
                AbortToken
            );
            await definitions.SaveAsync([group], [], [], [feature], [], [], AbortToken);
            (await definitions.GetGroupsListAsync(AbortToken)).Should().ContainSingle();
            (await definitions.GetFeaturesListAsync(AbortToken)).Should().ContainSingle();
        }

        // then
        var stored = await values.GetListAsync("Edition", "pro", AbortToken);
        stored.Select(x => x.Name).Should().BeEquivalentTo("Checkout.Enabled", "Checkout.Limit");
        (await definitions.GetFeaturesListAsync(AbortToken)).Should().ContainSingle(x => x.Name == "Checkout.Enabled");
    }

    [Fact]
    public async Task should_round_trip_definition_extra_properties_with_their_keys_and_values_as_written()
    {
        // given — keys that a camelCasing dictionary policy would rename, and values the store reads back as CLR
        // primitives
        await fixture.DropSchemaAsync(_Schema, AbortToken);
        using var host = fixture.CreateHost(_Schema);
        await host.StartAsync(AbortToken);
        var repository = host.Services.GetRequiredService<IFeatureDefinitionRecordRepository>();
        var group = new FeatureGroupDefinitionRecord(Guid.NewGuid(), "Billing", "Billing");
        group.SetProperty("Order", 5L).SetProperty("USD", "Default");
        var feature = new FeatureDefinitionRecord(Guid.NewGuid(), "Billing", "Billing.Invoices", null, "Invoices");
        feature.SetProperty("Group", "Billing").SetProperty("Enabled", true);

        // when
        await repository.SaveAsync([group], [], [], [feature], [], [], AbortToken);
        var storedGroup = (await repository.GetGroupsListAsync(AbortToken)).Single();
        var storedFeature = (await repository.GetFeaturesListAsync(AbortToken)).Single();

        // then — the definitions read back equal, so a re-seed finds nothing to update
        storedGroup.ExtraProperties.Should().BeEquivalentTo(group.ExtraProperties);
        storedFeature.ExtraProperties.Should().BeEquivalentTo(feature.ExtraProperties);
        storedGroup.HasSameData(group).Should().BeTrue();
        storedFeature.HasSameData(feature).Should().BeTrue();
    }

    [Fact]
    public void should_leave_the_shared_json_serializer_to_the_host()
    {
        // given — the shared serializer carries the host's JSON options for caches and blob metadata; a storage that
        // registered its own first would decide those options by registration order
        using var host = fixture.CreateHost(_Schema);

        // when
        var serializer = host.Services.GetService<IJsonSerializer>();

        // then
        serializer.Should().BeNull();
    }

    [Fact]
    public async Task should_save_a_value_batch_of_inserts_updates_and_deletes()
    {
        // given
        await fixture.DropSchemaAsync(_Schema, AbortToken);
        using var host = fixture.CreateHost(_Schema);
        await host.StartAsync(AbortToken);
        var repository = host.Services.GetRequiredService<IFeatureValueRecordRepository>();
        var kept = new FeatureValueRecord(Guid.NewGuid(), "Checkout.Enabled", "old", "Tenant", "t1");
        var removed = new FeatureValueRecord(Guid.NewGuid(), "Reports.Enabled", "old", "Tenant", "t1");
        await repository.InsertAsync(kept, AbortToken);
        await repository.InsertAsync(removed, AbortToken);
        var added = new FeatureValueRecord(Guid.NewGuid(), "Export.Enabled", "new", "Tenant", "t1");
        var changed = new FeatureValueRecord(kept.Id, "Checkout.Enabled", "new", "Tenant", "t1");

        // when
        await repository.SaveAsync([added], [changed], [removed], AbortToken);

        // then
        var stored = await repository.GetListAsync("Tenant", "t1", AbortToken);
        stored
            .Select(x => (x.Name, x.Value))
            .Should()
            .BeEquivalentTo([("Checkout.Enabled", "new"), ("Export.Enabled", "new")]);
    }

    [Fact]
    public async Task should_replace_a_value_row_atomically_when_deleting_and_inserting_the_same_key()
    {
        // given
        await fixture.DropSchemaAsync(_Schema, AbortToken);
        using var host = fixture.CreateHost(_Schema);
        await host.StartAsync(AbortToken);
        var repository = host.Services.GetRequiredService<IFeatureValueRecordRepository>();
        var original = new FeatureValueRecord(Guid.NewGuid(), "Checkout.Enabled", "v1", "Tenant", "t1");
        await repository.InsertAsync(original, AbortToken);

        // when replacing via SaveAsync (delete old row + insert replacement with new Id for the same natural key)
        var replacement = new FeatureValueRecord(Guid.NewGuid(), "Checkout.Enabled", "v2", "Tenant", "t1");
        await repository.SaveAsync([replacement], [], [original], AbortToken);

        // then
        var afterSave = await repository.FindAsync("Checkout.Enabled", "Tenant", "t1", AbortToken);
        afterSave.Should().NotBeNull();
        afterSave!.Id.Should().Be(replacement.Id);
        afterSave.Value.Should().Be("v2");

        // when replacing again via SaveIfVersionAsync
        var version = FeatureValueVersion.Compute("Tenant", "t1", ["Checkout.Enabled"], [afterSave]);
        var versionedReplacement = new FeatureValueRecord(Guid.NewGuid(), "Checkout.Enabled", "v3", "Tenant", "t1");
        await repository.SaveIfVersionAsync(
            ["Checkout.Enabled"],
            "Tenant",
            "t1",
            version,
            [versionedReplacement],
            [],
            [afterSave],
            AbortToken
        );

        // then
        var afterVersioned = await repository.FindAsync("Checkout.Enabled", "Tenant", "t1", AbortToken);
        afterVersioned.Should().NotBeNull();
        afterVersioned!.Id.Should().Be(versionedReplacement.Id);
        afterVersioned.Value.Should().Be("v3");
    }

    [Fact]
    public async Task should_advance_updated_at_on_consecutive_updates()
    {
        // given
        await fixture.DropSchemaAsync(_Schema, AbortToken);
        var t0 = new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(t0);
        using var host = fixture.CreateHost(_Schema, configureServices: services =>
            services.AddSingleton<TimeProvider>(clock)
        );
        await host.StartAsync(AbortToken);
        var repository = host.Services.GetRequiredService<IFeatureValueRecordRepository>();
        var store = new FeatureValueStore(
            Substitute.For<IFeatureDefinitionManager>(),
            repository,
            new SequentialGuidGenerator(SequentialGuidType.Version7),
            host.Services.GetRequiredService<ICache>(),
            NullLogger<FeatureValueStore>.Instance
        );

        await store.SetAsync("Checkout.Enabled", "v0", "Tenant", "t1", AbortToken);
        await store.SetAsync("Reports.Enabled", "r0", "Tenant", "t1", AbortToken);
        var initial = await repository.FindAsync("Checkout.Enabled", "Tenant", "t1", AbortToken);
        initial.Should().NotBeNull();
        initial!.CreatedAt.Should().Be(t0);
        initial.UpdatedAt.Should().BeNull();

        // when — first update at t1
        clock.Advance(TimeSpan.FromMinutes(5));
        var t1 = clock.GetUtcNow();
        await store.SetAsync("Checkout.Enabled", "v1", "Tenant", "t1", AbortToken);
        await store.SetAsync("Reports.Enabled", "r1", "Tenant", "t1", AbortToken);

        var firstUpdate = await repository.FindAsync("Checkout.Enabled", "Tenant", "t1", AbortToken);
        firstUpdate.Should().NotBeNull();
        firstUpdate!.CreatedAt.Should().Be(t0);
        firstUpdate.UpdatedAt.Should().Be(t1);

        // when — second update at t2 (single-row update on a record hydrated with UpdatedAt = t1)
        clock.Advance(TimeSpan.FromMinutes(5));
        var t2 = clock.GetUtcNow();
        await store.SetAsync("Checkout.Enabled", "v2", "Tenant", "t1", AbortToken);

        // then
        var secondUpdate = await repository.FindAsync("Checkout.Enabled", "Tenant", "t1", AbortToken);
        secondUpdate.Should().NotBeNull();
        secondUpdate!.CreatedAt.Should().Be(t0);
        secondUpdate.UpdatedAt.Should().Be(t2);

        // when — third update at t3 (multi-row batch update on records hydrated with non-null UpdatedAt)
        clock.Advance(TimeSpan.FromMinutes(5));
        var t3 = clock.GetUtcNow();
        await store.SetAllAsync(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["Checkout.Enabled"] = "v3",
                ["Reports.Enabled"] = "r3",
            },
            "Tenant",
            "t1",
            AbortToken
        );

        // then
        var batchUpdated = await repository.GetListAsync("Tenant", "t1", AbortToken);
        batchUpdated.Should().HaveCount(2);
        batchUpdated.Should().OnlyContain(x => x.CreatedAt == t0 && x.UpdatedAt == t3);
    }

    [Fact]
    public async Task should_read_only_the_requested_names_from_a_scope()
    {
        // given three values in one scope and a same-named value in another scope
        await fixture.DropSchemaAsync(_Schema, AbortToken);
        using var host = fixture.CreateHost(_Schema);
        await host.StartAsync(AbortToken);
        var repository = host.Services.GetRequiredService<IFeatureValueRecordRepository>();
        await repository.InsertAsync(
            new FeatureValueRecord(Guid.NewGuid(), "Checkout.Enabled", "a", "Tenant", "t1"),
            AbortToken
        );
        await repository.InsertAsync(
            new FeatureValueRecord(Guid.NewGuid(), "Reports.Enabled", "b", "Tenant", "t1"),
            AbortToken
        );
        await repository.InsertAsync(
            new FeatureValueRecord(Guid.NewGuid(), "Export.Enabled", "c", "Tenant", "t1"),
            AbortToken
        );
        await repository.InsertAsync(
            new FeatureValueRecord(Guid.NewGuid(), "Checkout.Enabled", "other", "Tenant", "t2"),
            AbortToken
        );

        // when
        var stored = await repository.GetListAsync(
            [with(StringComparer.Ordinal), "Checkout.Enabled", "Export.Enabled"],
            "Tenant",
            "t1",
            AbortToken
        );

        // then
        stored
            .Select(x => (x.Name, x.Value))
            .Should()
            .BeEquivalentTo([("Checkout.Enabled", "a"), ("Export.Enabled", "c")]);
    }

    [Fact]
    public async Task should_leave_every_value_unchanged_when_a_write_in_the_batch_fails()
    {
        // given
        await fixture.DropSchemaAsync(_Schema, AbortToken);
        using var host = fixture.CreateHost(_Schema);
        await host.StartAsync(AbortToken);
        var repository = host.Services.GetRequiredService<IFeatureValueRecordRepository>();
        var first = new FeatureValueRecord(Guid.NewGuid(), "Checkout.Enabled", "old", "Tenant", "t1");
        var second = new FeatureValueRecord(Guid.NewGuid(), "Reports.Enabled", "old", "Tenant", "t1");
        await repository.InsertAsync(first, AbortToken);
        await repository.InsertAsync(second, AbortToken);
        var added = new FeatureValueRecord(Guid.NewGuid(), "Export.Enabled", "new", "Tenant", "t1");
        var validUpdate = new FeatureValueRecord(first.Id, "Checkout.Enabled", "new", "Tenant", "t1");

        // the column rejects this value, so the batch fails after the insert and the first update already ran
        var failingUpdate = new FeatureValueRecord(
            second.Id,
            "Reports.Enabled",
            new string('x', FeatureValueRecordConstants.ValueMaxLength + 1),
            "Tenant",
            "t1"
        );

        // when
        var act = async () => await repository.SaveAsync([added], [validUpdate, failingUpdate], [], AbortToken);

        // then
        (await act.Should().ThrowAsync<DbException>()).Which.Should().BeAssignableTo(fixture.ProviderExceptionType);
        var stored = await repository.GetListAsync("Tenant", "t1", AbortToken);
        stored
            .Select(x => (x.Name, x.Value))
            .Should()
            .BeEquivalentTo([("Checkout.Enabled", "old"), ("Reports.Enabled", "old")]);
    }

    [Fact]
    public async Task should_roll_back_the_batch_when_an_updated_row_was_deleted_by_another_writer()
    {
        // given
        await fixture.DropSchemaAsync(_Schema, AbortToken);
        using var host = fixture.CreateHost(_Schema);
        await host.StartAsync(AbortToken);
        var repository = host.Services.GetRequiredService<IFeatureValueRecordRepository>();
        var added = new FeatureValueRecord(Guid.NewGuid(), "Checkout.Enabled", "new", "Tenant", "t1");
        var vanished = new FeatureValueRecord(Guid.NewGuid(), "Reports.Enabled", "new", "Tenant", "t1");

        // when the batch updates a row nobody stored (another writer deleted it after it was read)
        var act = async () => await repository.SaveAsync([added], [vanished], [], AbortToken);

        // then the whole batch fails and the insert that ran before it is rolled back
        await act.Should().ThrowAsync<DBConcurrencyException>();
        (await repository.GetListAsync("Tenant", "t1", AbortToken)).Should().BeEmpty();
    }

    [Fact]
    public async Task should_let_every_concurrent_writer_of_a_new_name_succeed()
    {
        // given
        await fixture.DropSchemaAsync(_Schema, AbortToken);
        using var host = fixture.CreateHost(_Schema);
        await host.StartAsync(AbortToken);
        // The store reads definitions only to warm its cache; the storage-only host does not register the
        // definition manager's dependencies, so the store is built over the host's real repository and cache.
        var store = new FeatureValueStore(
            Substitute.For<IFeatureDefinitionManager>(),
            host.Services.GetRequiredService<IFeatureValueRecordRepository>(),
            new SequentialGuidGenerator(SequentialGuidType.Version7),
            host.Services.GetRequiredService<ICache>(),
            NullLogger<FeatureValueStore>.Instance
        );
        var repository = host.Services.GetRequiredService<IFeatureValueRecordRepository>();

        // when several writers set the same, not yet stored, name at once
        var writes = Enumerable
            .Range(0, 8)
            .Select(i =>
                store.SetAllAsync(
                    new Dictionary<string, string?>(StringComparer.Ordinal) { ["Checkout.Enabled"] = $"v{i}" },
                    "Tenant",
                    "t1",
                    AbortToken
                )
            );
        await Task.WhenAll(writes);

        // then every write succeeds and exactly one row holds one of their values
        var stored = await repository.GetListAsync("Tenant", "t1", AbortToken);
        stored.Should().ContainSingle().Which.Value.Should().MatchRegex("^v[0-7]$");
    }

    [Fact]
    public async Task should_refuse_padded_raw_scope_keys_before_writing_any_enlisted_rows()
    {
        await fixture.DropSchemaAsync(_Schema, AbortToken);
        using var host = fixture.CreateHost(_Schema);
        await host.StartAsync(AbortToken);
        var repository = host.Services.GetRequiredService<IFeatureValueRecordRepository>();
        var stored = new FeatureValueRecord(Guid.NewGuid(), "Checkout.Enabled", "true", "Tenant", "acme");
        await repository.InsertAsync(stored, AbortToken);
        await using var connection = fixture.CreateConnection(fixture.ConnectionString);
        await using var unit = await fixture.BeginUnitOfWorkAsync(
            host.Services.GetRequiredService<IUnitOfWorkFactory>(),
            connection,
            AbortToken
        );
        var batchRow = new FeatureValueRecord(Guid.NewGuid(), "Checkout.Enabled", "true", "Tenant", "second");
        var padded = new FeatureValueRecord(Guid.NewGuid(), "Checkout.Enabled", "true", "Tenant", "acme ");

        var find = () => repository.FindAsync("Checkout.Enabled", "Tenant", "acme ", AbortToken);
        var findNullProvider = () => repository.FindAsync("Checkout.Enabled", null!, "acme", AbortToken);
        var readEnlisted = async () => await repository.GetListEnlistedAsync(unit, "Tenant", "acme ", AbortToken);
        var save = async () => await repository.SaveEnlistedAsync(unit, [batchRow, padded], [], [], AbortToken);
        var saveVersioned = () =>
            repository.SaveIfVersionAsync(["Checkout.Enabled"], "Tenant", "acme ", "unused", [], [], [], AbortToken);

        await find.Should().ThrowExactlyAsync<ArgumentException>().WithParameterName("providerKey");
        await findNullProvider.Should().ThrowExactlyAsync<ArgumentNullException>().WithParameterName("providerName");
        await readEnlisted.Should().ThrowExactlyAsync<ArgumentException>().WithParameterName("providerKey");
        await save.Should().ThrowExactlyAsync<ArgumentException>().WithParameterName("providerKey");
        await saveVersioned.Should().ThrowExactlyAsync<ArgumentException>().WithParameterName("providerKey");
        await unit.CompleteAsync(AbortToken);

        var found = await repository.FindAsync("Checkout.Enabled", "Tenant", "acme", AbortToken);
        found.Should().NotBeNull();
        found!.Id.Should().Be(stored.Id);
        (await repository.FindAsync("Checkout.Enabled", "Tenant", "second", AbortToken)).Should().BeNull();
    }

    [Fact]
    public async Task should_refuse_a_padded_provider_key_and_leave_the_unpadded_row_intact()
    {
        // given a stored "acme" row; SQL Server compares "acme " equal to it, PostgreSQL does not
        await fixture.DropSchemaAsync(_Schema, AbortToken);
        using var host = fixture.CreateHost(_Schema);
        await host.StartAsync(AbortToken);
        var repository = host.Services.GetRequiredService<IFeatureValueRecordRepository>();
        var store = new FeatureValueStore(
            Substitute.For<IFeatureDefinitionManager>(),
            repository,
            new SequentialGuidGenerator(SequentialGuidType.Version7),
            host.Services.GetRequiredService<ICache>(),
            NullLogger<FeatureValueStore>.Instance
        );
        await repository.InsertAsync(
            new FeatureValueRecord(Guid.NewGuid(), "Checkout.Enabled", "true", "Tenant", "acme"),
            AbortToken
        );

        // when
        var set = async () => await store.SetAsync("Checkout.Enabled", "false", "Tenant", "acme ", AbortToken);
        var get = async () => await store.GetOrDefaultAsync("Checkout.Enabled", "Tenant", "acme ", AbortToken);
        var delete = async () => await store.DeleteAsync("Checkout.Enabled", "Tenant", "acme ", AbortToken);

        // then
        await set.Should().ThrowExactlyAsync<ArgumentException>();
        await get.Should().ThrowExactlyAsync<ArgumentException>();
        await delete.Should().ThrowExactlyAsync<ArgumentException>();
        var stored = await repository.GetListAsync("Tenant", "acme", AbortToken);
        stored.Should().ContainSingle().Which.Value.Should().Be("true");
    }

    [Fact]
    public async Task should_not_match_a_stored_prefix_when_a_lookup_value_is_longer_than_its_column()
    {
        // given a row whose name and provider key fill their columns
        await fixture.DropSchemaAsync(_Schema, AbortToken);
        using var host = fixture.CreateHost(_Schema);
        await host.StartAsync(AbortToken);
        var repository = host.Services.GetRequiredService<IFeatureValueRecordRepository>();
        var name = new string('n', FeatureValueRecordConstants.NameMaxLength);
        var providerKey = new string('k', FeatureValueRecordConstants.ProviderKeyMaxLength);
        await repository.InsertAsync(
            new FeatureValueRecord(Guid.NewGuid(), name, "v", "Tenant", providerKey),
            AbortToken
        );

        // when each lookup carries one character more than the column holds
        var found = await repository.FindAsync(name + "x", "Tenant", providerKey, AbortToken);
        var all = await repository.FindAllAsync(name + "x", providerName: null, providerKey: null, AbortToken);
        var byNames = await repository.GetListAsync(
            [with(StringComparer.Ordinal), name + "x"],
            "Tenant",
            providerKey,
            AbortToken
        );
        var byScope = await repository.GetListAsync("Tenant", providerKey + "x", AbortToken);

        // then none of them matches the stored row, which is the lookup value's prefix
        found.Should().BeNull();
        all.Should().BeEmpty();
        byNames.Should().BeEmpty();
        byScope.Should().BeEmpty();
    }

    private const string _LengthsSchema = "features_lengths";

    // The shape a consumer app composes from two prefixed identifiers: 72 characters, past the default 64.
    private static readonly string _LongProviderKey = "ws_" + new string('a', 32) + ":usr_" + new string('b', 32);

    [Fact]
    public async Task should_create_every_column_at_its_configured_length()
    {
        Assert.SkipUnless(
            fixture.SupportsInformationSchemaColumnLengths,
            "The engine has no INFORMATION_SCHEMA.COLUMNS view; length checks run through CHECK constraints."
        );

        // given — a distinct length per option, so a column wired to the wrong option shows
        await fixture.DropSchemaAsync(_LengthsSchema, AbortToken);
        using var host = fixture.CreateHost(_LengthsSchema, configureServices: services =>
            services.Configure<FeaturesStorageOptions>(options =>
            {
                options.FeatureValuesNameMaxLength = 201;
                options.FeatureValuesValueMaxLength = 202;
                options.FeatureValuesProviderNameMaxLength = 203;
                options.FeatureValuesProviderKeyMaxLength = 204;
                options.FeatureDefinitionsNameMaxLength = 205;
                options.FeatureDefinitionsDisplayNameMaxLength = 206;
                options.FeatureDefinitionsDescriptionMaxLength = 207;
                options.FeatureDefinitionsDefaultValueMaxLength = 208;
                options.FeatureDefinitionsProvidersMaxLength = 209;
                options.FeatureGroupDefinitionsNameMaxLength = 210;
                options.FeatureGroupDefinitionsDisplayNameMaxLength = 211;
            })
        );

        // when
        await host.StartAsync(AbortToken);
        var lengths = await _ReadColumnLengthsAsync(_LengthsSchema);

        // then
        lengths
            .Should()
            .BeEquivalentTo(
                new Dictionary<string, int>(StringComparer.Ordinal)
                {
                    ["featurevalues.name"] = 201,
                    ["featurevalues.value"] = 202,
                    ["featurevalues.providername"] = 203,
                    ["featurevalues.providerkey"] = 204,
                    ["featurevaluescopes.providername"] = 203,
                    ["featurevaluescopes.providerkey"] = 204,
                    ["featuredefinitions.name"] = 205,
                    ["featuredefinitions.parentname"] = 205,
                    ["featuredefinitions.displayname"] = 206,
                    ["featuredefinitions.description"] = 207,
                    ["featuredefinitions.defaultvalue"] = 208,
                    ["featuredefinitions.providers"] = 209,
                    ["featuredefinitions.groupname"] = 210,
                    ["featuregroupdefinitions.name"] = 210,
                    ["featuregroupdefinitions.displayname"] = 211,
                }
            );
    }

    [Fact]
    public async Task should_round_trip_a_72_character_provider_key_when_its_column_is_widened_to_128()
    {
        // given
        await fixture.DropSchemaAsync(_LengthsSchema, AbortToken);
        using var host = fixture.CreateHost(_LengthsSchema, configureServices: services =>
            services.Configure<FeaturesStorageOptions>(options => options.FeatureValuesProviderKeyMaxLength = 128)
        );
        await host.StartAsync(AbortToken);
        var repository = host.Services.GetRequiredService<IFeatureValueRecordRepository>();
        var record = new FeatureValueRecord(Guid.NewGuid(), "Name", "v", "Tenant", _LongProviderKey);

        // when
        await repository.InsertAsync(record, AbortToken);
        var found = await repository.FindAsync("Name", "Tenant", _LongProviderKey, AbortToken);
        var listed = await repository.GetListAsync("Tenant", _LongProviderKey, AbortToken);
        await repository.DeleteAsync([record], AbortToken);
        var afterDelete = await repository.FindAsync("Name", "Tenant", _LongProviderKey, AbortToken);

        // then
        _LongProviderKey.Should().HaveLength(72);
        found.Should().NotBeNull();
        found!.ProviderKey.Should().Be(_LongProviderKey);
        listed.Should().ContainSingle().Which.Id.Should().Be(record.Id);
        afterDelete.Should().BeNull();
    }

    [Fact]
    public async Task should_reject_a_72_character_provider_key_at_the_default_length()
    {
        // given — the default stays 64, so an application that configures nothing keeps the schema it had
        await fixture.DropSchemaAsync(_LengthsSchema, AbortToken);
        using var host = fixture.CreateHost(_LengthsSchema);
        await host.StartAsync(AbortToken);
        var repository = host.Services.GetRequiredService<IFeatureValueRecordRepository>();
        var record = new FeatureValueRecord(Guid.NewGuid(), "Name", "v", "Tenant", _LongProviderKey);

        // when
        var act = () => repository.InsertAsync(record, AbortToken);

        // then the refusal names the option, which the database cannot do
        (await act.Should().ThrowAsync<ArgumentException>())
            .Which.Message.Should()
            .StartWith(
                "A key of 72 characters does not fit its column, which holds 64. Raise "
                    + "`FeaturesStorageOptions.FeatureValuesProviderKeyMaxLength`, and widen the column in a database that already has the table."
            );
    }

    [Fact]
    public async Task should_refuse_a_versioned_save_after_another_save_of_the_group()
    {
        // given a group read with its version, then changed by another writer
        await fixture.DropSchemaAsync(_Schema, AbortToken);
        using var host = fixture.CreateHost(_Schema);
        await host.StartAsync(AbortToken);
        var store = _CreateStore(host);
        await store.SetAllAsync(
            _Values(("Checkout.Enabled", "true"), ("Checkout.Limit", "10")),
            "Tenant",
            "t1",
            AbortToken
        );
        var read = await store.GetAllVersionedAsync(["Checkout.Enabled", "Checkout.Limit"], "Tenant", "t1", AbortToken);
        await store.SetAllAsync(_Values(("Checkout.Enabled", "false")), "Tenant", "t1", AbortToken);

        // when
        var act = () =>
            store.SetAllVersionedAsync(
                _Values(("Checkout.Enabled", "false"), ("Checkout.Limit", "20")),
                "Tenant",
                "t1",
                read.Version,
                AbortToken
            );

        // then
        await act.Should().ThrowExactlyAsync<DBConcurrencyException>();
        var stored = await store.GetAllVersionedAsync(
            ["Checkout.Enabled", "Checkout.Limit"],
            "Tenant",
            "t1",
            AbortToken
        );
        stored
            .Values.Should()
            .BeEquivalentTo([new FeatureValue("Checkout.Enabled", "false"), new FeatureValue("Checkout.Limit", "10")]);
        stored.Version.Should().NotBe(read.Version);
    }

    [Fact]
    public async Task should_refuse_a_versioned_save_after_another_writer_stored_an_absent_name()
    {
        // given a group with nothing stored, then one of its names stored by someone else
        await fixture.DropSchemaAsync(_Schema, AbortToken);
        using var host = fixture.CreateHost(_Schema);
        await host.StartAsync(AbortToken);
        var store = _CreateStore(host);
        var read = await store.GetAllVersionedAsync(["Checkout.Enabled", "Checkout.Limit"], "Tenant", "t1", AbortToken);
        await store.SetAllAsync(_Values(("Checkout.Limit", "10")), "Tenant", "t1", AbortToken);

        // when the stale form saves the other name and leaves this one empty
        var act = () =>
            store.SetAllVersionedAsync(
                _Values(("Checkout.Enabled", "true"), ("Checkout.Limit", null)),
                "Tenant",
                "t1",
                read.Version,
                AbortToken
            );

        // then
        await act.Should().ThrowExactlyAsync<DBConcurrencyException>();
        var stored = await store.GetAllVersionedAsync(
            ["Checkout.Enabled", "Checkout.Limit"],
            "Tenant",
            "t1",
            AbortToken
        );
        stored
            .Values.Should()
            .BeEquivalentTo([new FeatureValue("Checkout.Enabled", null), new FeatureValue("Checkout.Limit", "10")]);
    }

    [Fact]
    public async Task should_save_a_current_versioned_group_and_give_it_a_new_version()
    {
        // given
        await fixture.DropSchemaAsync(_Schema, AbortToken);
        using var host = fixture.CreateHost(_Schema);
        await host.StartAsync(AbortToken);
        var store = _CreateStore(host);
        await store.SetAllAsync(
            _Values(("Checkout.Enabled", "true"), ("Checkout.Limit", "10")),
            "Tenant",
            "t1",
            AbortToken
        );
        var read = await store.GetAllVersionedAsync(
            ["Checkout.Enabled", "Checkout.Limit", "Checkout.Region"],
            "Tenant",
            "t1",
            AbortToken
        );

        // when the form changes one value, clears one, and adds one
        var committedVersion = await store.SetAllVersionedAsync(
            _Values(("Checkout.Enabled", "false"), ("Checkout.Limit", null), ("Checkout.Region", "eu")),
            "Tenant",
            "t1",
            read.Version,
            AbortToken
        );
        var replay = () =>
            store.SetAllVersionedAsync(_Values(("Checkout.Enabled", "true")), "Tenant", "t1", read.Version, AbortToken);

        // then
        var stored = await store.GetAllVersionedAsync(
            ["Checkout.Enabled", "Checkout.Limit", "Checkout.Region"],
            "Tenant",
            "t1",
            AbortToken
        );
        stored
            .Values.Should()
            .BeEquivalentTo([
                new FeatureValue("Checkout.Enabled", "false"),
                new FeatureValue("Checkout.Limit", null),
                new FeatureValue("Checkout.Region", "eu"),
            ]);
        stored.Version.Should().NotBe(read.Version);
        committedVersion.Should().Be(stored.Version);
        await replay.Should().ThrowExactlyAsync<DBConcurrencyException>();
    }

    [Fact]
    public async Task should_give_each_scope_and_name_set_its_own_version_when_nothing_is_stored()
    {
        // given
        await fixture.DropSchemaAsync(_Schema, AbortToken);
        using var host = fixture.CreateHost(_Schema);
        await host.StartAsync(AbortToken);
        var store = _CreateStore(host);

        // when
        var tenant1 = await store.GetAllVersionedAsync(
            ["Checkout.Enabled", "Checkout.Limit"],
            "Tenant",
            "t1",
            AbortToken
        );
        var tenant1Again = await store.GetAllVersionedAsync(
            ["Checkout.Limit", "Checkout.Enabled"],
            "Tenant",
            "t1",
            AbortToken
        );
        var tenant2 = await store.GetAllVersionedAsync(
            ["Checkout.Enabled", "Checkout.Limit"],
            "Tenant",
            "t2",
            AbortToken
        );
        var subset = await store.GetAllVersionedAsync(["Checkout.Enabled"], "Tenant", "t1", AbortToken);
        var subsetSave = () =>
            store.SetAllVersionedAsync(
                _Values(("Checkout.Enabled", "true")),
                "Tenant",
                "t1",
                tenant1.Version,
                AbortToken
            );

        // then a version read for one scope or name set never authorizes a save of another
        tenant1Again.Version.Should().Be(tenant1.Version);
        new[] { tenant1.Version, tenant2.Version, subset.Version }.Should().OnlyHaveUniqueItems();
        await subsetSave.Should().ThrowExactlyAsync<DBConcurrencyException>();
    }

    [Fact]
    public async Task should_let_exactly_one_of_two_saves_from_the_same_version_succeed()
    {
        // given two forms read the same empty group; each sets a different name and leaves the other empty, a pair
        // of writes that touch no common row
        await fixture.DropSchemaAsync(_Schema, AbortToken);
        using var host = fixture.CreateHost(_Schema);
        await host.StartAsync(AbortToken);
        var store = _CreateStore(host);
        var read = await store.GetAllVersionedAsync(["Checkout.Enabled", "Checkout.Limit"], "Tenant", "t1", AbortToken);

        // when both save at once
        var results = await Task.WhenAll(
            _TrySaveAsync(store, _Values(("Checkout.Enabled", "true"), ("Checkout.Limit", null)), read.Version),
            _TrySaveAsync(store, _Values(("Checkout.Enabled", null), ("Checkout.Limit", "10")), read.Version)
        );

        // then
        results.Should().ContainSingle(saved => saved);
        var stored = await store.GetAllVersionedAsync(
            ["Checkout.Enabled", "Checkout.Limit"],
            "Tenant",
            "t1",
            AbortToken
        );
        stored.Values.Count(x => x.Value is not null).Should().Be(1);
    }

    [Fact]
    public async Task should_write_nothing_when_the_repository_sees_a_stale_version()
    {
        // given
        await fixture.DropSchemaAsync(_Schema, AbortToken);
        using var host = fixture.CreateHost(_Schema);
        await host.StartAsync(AbortToken);
        var repository = host.Services.GetRequiredService<IFeatureValueRecordRepository>();
        var existing = new FeatureValueRecord(Guid.NewGuid(), "Checkout.Limit", "10", "Tenant", "t1");
        await repository.InsertAsync(existing, AbortToken);
        var staleVersion = FeatureValueVersion.Compute("Tenant", "t1", ["Checkout.Enabled", "Checkout.Limit"], []);
        var added = new FeatureValueRecord(Guid.NewGuid(), "Checkout.Enabled", "true", "Tenant", "t1");

        // when
        var act = () =>
            repository.SaveIfVersionAsync(
                ["Checkout.Enabled", "Checkout.Limit"],
                "Tenant",
                "t1",
                staleVersion,
                [added],
                [],
                [existing],
                AbortToken
            );

        // then
        await act.Should().ThrowExactlyAsync<DBConcurrencyException>();
        var stored = await repository.GetListAsync("Tenant", "t1", AbortToken);
        stored.Should().ContainSingle().Which.Should().BeEquivalentTo(existing);
    }

    [Fact]
    public async Task should_preserve_an_unchanged_version_and_accept_an_absent_set_cleared_version()
    {
        await fixture.DropSchemaAsync(_Schema, AbortToken);
        using var host = fixture.CreateHost(_Schema);
        await host.StartAsync(AbortToken);
        var store = _CreateStore(host);
        var absent = await store.GetAllVersionedAsync(["Theme", "Font"], "Tenant", "t1", AbortToken);

        var added = await store.SetAllVersionedAsync(
            _Values(("Theme", "Dark"), ("Font", null)),
            "Tenant",
            "t1",
            absent.Version,
            AbortToken
        );
        var unchanged = await store.SetAllVersionedAsync(
            _Values(("Theme", "Dark"), ("Font", null)),
            "Tenant",
            "t1",
            added,
            AbortToken
        );
        unchanged.Should().Be(added);
        var cleared = await store.SetAllVersionedAsync(
            _Values(("Theme", null), ("Font", null)),
            "Tenant",
            "t1",
            unchanged,
            AbortToken
        );
        cleared.Should().Be(absent.Version);

        var restored = await store.SetAllVersionedAsync(
            _Values(("Theme", "Dark"), ("Font", null)),
            "Tenant",
            "t1",
            absent.Version,
            AbortToken
        );
        var current = await store.GetAllVersionedAsync(["Theme", "Font"], "Tenant", "t1", AbortToken);
        restored.Should().Be(current.Version);
    }

    [Fact]
    public async Task should_batch_insert_update_and_delete_multiple_records_atomically()
    {
        // given — seed 4 records so we can batch-update 2, delete 2, and insert 2 in one SaveAsync
        await fixture.DropSchemaAsync(_Schema, AbortToken);
        using var host = fixture.CreateHost(_Schema);
        await host.StartAsync(AbortToken);
        var repository = host.Services.GetRequiredService<IFeatureValueRecordRepository>();
        var r1 = new FeatureValueRecord(Guid.NewGuid(), "F1", "v1", "Tenant", "t-batch");
        var r2 = new FeatureValueRecord(Guid.NewGuid(), "F2", "v2", "Tenant", "t-batch");
        var r3 = new FeatureValueRecord(Guid.NewGuid(), "F3", "v3", "Tenant", "t-batch");
        var r4 = new FeatureValueRecord(Guid.NewGuid(), "F4", "v4", "Tenant", "t-batch");
        await repository.SaveAsync([r1, r2, r3, r4], [], [], AbortToken);

        // when — multi-row insert + multi-row update + multi-row delete in one call
        var u1 = new FeatureValueRecord(r1.Id, "F1", "v1-updated", "Tenant", "t-batch");
        var u2 = new FeatureValueRecord(r2.Id, "F2", "v2-updated", "Tenant", "t-batch");
        var r5 = new FeatureValueRecord(Guid.NewGuid(), "F5", "v5", "Tenant", "t-batch");
        var r6 = new FeatureValueRecord(Guid.NewGuid(), "F6", "v6", "Tenant", "t-batch");
        await repository.SaveAsync([r5, r6], [u1, u2], [r3, r4], AbortToken);

        // then
        var rows = await repository.GetListAsync("Tenant", "t-batch", AbortToken);
        rows.Select(x => (x.Name, x.Value))
            .Should()
            .BeEquivalentTo([("F1", "v1-updated"), ("F2", "v2-updated"), ("F5", "v5"), ("F6", "v6")]);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public async Task should_store_read_and_clear_a_blank_value(string blank)
    {
        // given — one name with a stored value and one without
        await fixture.DropSchemaAsync(_Schema, AbortToken);
        using var host = fixture.CreateHost(_Schema);
        await host.StartAsync(AbortToken);
        var repository = host.Services.GetRequiredService<IFeatureValueRecordRepository>();
        var store = _CreateStore(host);
        await store.SetAllAsync(_Values(("F1", "v1")), "Tenant", "t-blank", AbortToken);

        // when
        await store.SetAllAsync(_Values(("F1", blank), ("F2", blank)), "Tenant", "t-blank", AbortToken);
        var stored = await repository.GetListAsync("Tenant", "t-blank", AbortToken);
        await store.SetAllAsync(_Values(("F1", null), ("F2", null)), "Tenant", "t-blank", AbortToken);
        var cleared = await repository.GetListAsync("Tenant", "t-blank", AbortToken);

        // then
        stored.Select(x => (x.Name, x.Value)).Should().BeEquivalentTo([("F1", blank), ("F2", blank)]);
        cleared.Should().BeEmpty();
    }

    [Fact]
    public async Task should_roll_back_whole_batch_when_any_updated_record_was_deleted_concurrently()
    {
        // given — two existing records, one of which is deleted before the batch update runs
        await fixture.DropSchemaAsync(_Schema, AbortToken);
        using var host = fixture.CreateHost(_Schema);
        await host.StartAsync(AbortToken);
        var repository = host.Services.GetRequiredService<IFeatureValueRecordRepository>();
        var kept = new FeatureValueRecord(Guid.NewGuid(), "F1", "original", "Tenant", "t-race");
        var deleted = new FeatureValueRecord(Guid.NewGuid(), "F2", "gone", "Tenant", "t-race");
        await repository.SaveAsync([kept, deleted], [], [], AbortToken);
        await repository.DeleteAsync([deleted], AbortToken);

        // when — a multi-row update batch contains both the live row and the deleted row
        var updatedKept = new FeatureValueRecord(kept.Id, "F1", "should-roll-back", "Tenant", "t-race");
        var updatedDeleted = new FeatureValueRecord(deleted.Id, "F2", "missing", "Tenant", "t-race");
        var act = () => repository.SaveAsync([], [updatedKept, updatedDeleted], [], AbortToken);

        // then — the concurrency failure rolls back the live row's update too
        await act.Should().ThrowExactlyAsync<DBConcurrencyException>();
        var stored = await repository.FindAsync("F1", "Tenant", "t-race", AbortToken);
        stored.Should().NotBeNull();
        stored!.Value.Should().Be("original");
    }

    [Fact]
    public async Task should_delete_all_values_of_a_scope_in_one_call_without_touching_other_scopes()
    {
        // given
        await fixture.DropSchemaAsync(_Schema, AbortToken);
        using var host = fixture.CreateHost(_Schema);
        await host.StartAsync(AbortToken);
        var store = _CreateStore(host);
        await store.SetAllAsync(_Values(("F1", "a"), ("F2", "b"), ("F3", "c")), "Tenant", "t1", AbortToken);
        await store.SetAllAsync(_Values(("F1", "other")), "Tenant", "t2", AbortToken);
        // warm cache for t1
        (await store.GetOrDefaultAsync("F1", "Tenant", "t1", AbortToken)).Should().Be("a");

        // when
        var removed = await store.DeleteAsync("Tenant", "t1", AbortToken);

        // then
        removed.Should().BeEquivalentTo(["F1", "F2", "F3"]);
        (await store.GetOrDefaultAsync("F1", "Tenant", "t1", AbortToken)).Should().BeNull();
        (await store.GetOrDefaultAsync("F2", "Tenant", "t1", AbortToken)).Should().BeNull();
        (await store.GetOrDefaultAsync("F1", "Tenant", "t2", AbortToken)).Should().Be("other");
    }

    private async Task<bool> _TrySaveAsync(FeatureValueStore store, Dictionary<string, string?> values, string version)
    {
        try
        {
            await store.SetAllVersionedAsync(values, "Tenant", "t1", version, AbortToken);

            return true;
        }
        catch (DBConcurrencyException)
        {
            return false;
        }
    }

    private static FeatureValueStore _CreateStore(IHost host)
    {
        // The storage-only host does not register the definition manager's dependencies, and versioned reads and
        // writes never consult definitions.
        return new FeatureValueStore(
            Substitute.For<IFeatureDefinitionManager>(),
            host.Services.GetRequiredService<IFeatureValueRecordRepository>(),
            new SequentialGuidGenerator(SequentialGuidType.Version7),
            host.Services.GetRequiredService<ICache>(),
            NullLogger<FeatureValueStore>.Instance
        );
    }

    private static Dictionary<string, string?> _Values(params (string Name, string? Value)[] values)
    {
        return values.ToDictionary(x => x.Name, x => x.Value, StringComparer.Ordinal);
    }

    // INFORMATION_SCHEMA reads the same on both databases. Keys are lower-cased with underscores removed, so one
    // expectation reads on either naming style.
    private async Task<Dictionary<string, int>> _ReadColumnLengthsAsync(string schema)
    {
        await using var connection = fixture.CreateConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT TABLE_NAME, COLUMN_NAME, CHARACTER_MAXIMUM_LENGTH
            FROM INFORMATION_SCHEMA.COLUMNS
            WHERE TABLE_SCHEMA = '{schema}' AND CHARACTER_MAXIMUM_LENGTH > 0
            """;
        await using var reader = await command.ExecuteReaderAsync(AbortToken);
        var lengths = new Dictionary<string, int>(StringComparer.Ordinal);

        while (await reader.ReadAsync(AbortToken))
        {
            var table = reader.GetString(0);

            if (!table.StartsWith(SchemaRunner.HistoryTableName, StringComparison.Ordinal))
            {
                lengths[_NormalizeName(table) + "." + _NormalizeName(reader.GetString(1))] = reader.GetInt32(2);
            }
        }

        return lengths;
    }

    private static string _NormalizeName(string name)
    {
        return name.Replace("_", "", StringComparison.Ordinal).ToLowerInvariant();
    }

    private sealed class ManualTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private DateTimeOffset _utcNow = utcNow;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta) => _utcNow += delta;
    }
}
