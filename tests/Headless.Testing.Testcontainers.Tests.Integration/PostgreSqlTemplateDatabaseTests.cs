// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Testcontainers;
using Headless.Testing.Tests;
using Npgsql;

namespace Tests;

/// <summary>
/// A fixture on a private server whose database is cloned from a provisioned template. It runs privately because
/// these tests build and evict templates, which on the shared server would push out templates other runs rely on.
/// </summary>
[CollectionDefinition(DisableParallelization = true)]
public sealed class PostgreSqlTemplatedFixture
    : HeadlessPostgreSqlFixture,
        ICollectionFixture<PostgreSqlTemplatedFixture>
{
    public const string Key = "headless-testing-template-self-test";

    private int _provisionCount;

    /// <summary>
    /// How often the fixture's own start built the template. A later clone can build it again, because another test
    /// evicts it.
    /// </summary>
    public int ProvisionCountAtStart { get; private set; }

    protected override bool ShareContainer => false;

    protected override string TemplateKey => Key;

    protected override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        ProvisionCountAtStart = _provisionCount;
    }

    protected override async Task ProvisionTemplateAsync(string connectionString, CancellationToken cancellationToken)
    {
        _provisionCount++;
        await PostgreSqlTemplateDatabaseTests.CreateSchemaAsync(connectionString, cancellationToken);

        // A pooled connection left open by the provisioning must not block the clone.
        await using var lingering = new NpgsqlConnection(connectionString);
        await lingering.OpenAsync(cancellationToken);
    }
}

[Collection<PostgreSqlTemplatedFixture>]
public sealed class PostgreSqlTemplateDatabaseTests(PostgreSqlTemplatedFixture fixture) : TestBase
{
    [Fact]
    public async Task should_clone_the_fixture_database_with_the_template_schema_and_seed_data()
    {
        // then
        fixture.ProvisionCountAtStart.Should().Be(1);
        fixture.DatabaseName.Should().MatchRegex("^hf_[0-9a-f]{12}$");
        (await _ScalarAsync(fixture.ConnectionString, "SELECT count(*) FROM app.widgets;")).Should().Be(3L);
        (await _ScalarAsync(fixture.ConnectionString, "SELECT name FROM app.widgets WHERE id = 2;"))
            .Should()
            .Be("second");
    }

    [Fact]
    public async Task should_build_a_template_once_when_fixtures_start_concurrently()
    {
        // given
        var key = "concurrent-" + Guid.NewGuid().ToString("N");
        var provisions = 0;

        async Task provision(string connectionString, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref provisions);
            await CreateSchemaAsync(connectionString, cancellationToken);
        }

        // when
        var owners = await Task.WhenAll(
            Enumerable
                .Range(0, 6)
                .Select(async _ =>
                {
                    var template = await PostgreSqlTemplateDatabase.EnsureAsync(
                        fixture.AdminConnectionString,
                        key,
                        provision,
                        AbortToken
                    );

                    return await PostgreSqlDatabaseOwnership.CreateAsync(
                        () => fixture.AdminConnectionString,
                        template,
                        AbortToken
                    );
                })
        );

        // then
        try
        {
            provisions.Should().Be(1);

            foreach (var owner in owners)
            {
                (await _ScalarAsync(fixture.ConnectionStringFor(owner.OwnerId), "SELECT count(*) FROM app.widgets;"))
                    .Should()
                    .Be(3L);
            }

            var template = PostgreSqlTemplateDatabase.NameFor(key);
            (await _ScalarAsync(fixture.AdminConnectionString, _TemplateStateSql(template)))
                .Should()
                .Be("template:true allow_connections:false");
        }
        finally
        {
            foreach (var owner in owners)
            {
                await owner.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task should_keep_templates_through_the_dead_owner_sweep()
    {
        // given
        var template = await PostgreSqlTemplateDatabase.EnsureAsync(
            fixture.AdminConnectionString,
            "sweep-" + Guid.NewGuid().ToString("N"),
            CreateSchemaAsync,
            AbortToken
        );
        var orphan = TestDatabaseOwner.NewId();
        await _ExecuteAsync(fixture.AdminConnectionString, $"CREATE DATABASE \"{orphan}\";");

        // when
        var next = await PostgreSqlDatabaseOwnership.CreateAsync(() => fixture.AdminConnectionString, AbortToken);
        await next.DisposeAsync();

        // then
        var databases = await _DatabasesAsync();
        databases.Should().NotContain(orphan);
        databases.Should().Contain(template, "a template has no owner, so the sweep never drops it");
        TestDatabaseOwner.OwnerOf(template).Should().BeNull();
    }

    [Fact]
    public async Task should_rebuild_a_template_whose_builder_died_before_marking_it_ready()
    {
        // given: a database with the template's name but no ready marker, as a killed build leaves it
        var key = "abandoned-" + Guid.NewGuid().ToString("N");
        var template = PostgreSqlTemplateDatabase.NameFor(key);
        await _ExecuteAsync(fixture.AdminConnectionString, $"CREATE DATABASE \"{template}\";");

        // when
        await PostgreSqlTemplateDatabase.EnsureAsync(fixture.AdminConnectionString, key, CreateSchemaAsync, AbortToken);

        // then
        (await _ScalarAsync(fixture.AdminConnectionString, _TemplateStateSql(template)))
            .Should()
            .Be("template:true allow_connections:false");
    }

    [Fact]
    public async Task should_not_mark_a_template_ready_when_provisioning_fails()
    {
        // given
        var key = "failing-" + Guid.NewGuid().ToString("N");

        // when
        var act = () =>
            PostgreSqlTemplateDatabase.EnsureAsync(
                fixture.AdminConnectionString,
                key,
                (_, _) => throw new InvalidOperationException("migration failed"),
                AbortToken
            );

        // then
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("migration failed");
        (await _DatabasesAsync()).Should().NotContain(PostgreSqlTemplateDatabase.NameFor(key));
    }

    [Fact]
    public async Task should_preserve_original_provision_failure_when_lock_connection_breaks_before_cleanup()
    {
        // given
        var key = "broken-lock-" + Guid.NewGuid().ToString("N");
        var templateName = PostgreSqlTemplateDatabase.NameFor(key);

        // when: terminate the lockConnection backend holding the template advisory lock, then fail provisioning
        var act = () =>
            PostgreSqlTemplateDatabase.EnsureAsync(
                fixture.AdminConnectionString,
                key,
                async (_, ct) =>
                {
                    await using var terminator = new NpgsqlConnection(fixture.AdminConnectionString);
                    await terminator.OpenAsync(ct);
                    await using var cmd = new NpgsqlCommand(
                        """
                        SELECT count(*)
                        FROM (
                            SELECT pg_terminate_backend(l.pid)
                            FROM pg_locks l
                            WHERE l.locktype = 'advisory'
                              AND l.objsubid = 1
                              AND ((l.classid::bigint << 32) | l.objid::bigint) = hashtextextended(@lockName, 0)
                              AND l.pid <> pg_backend_pid()
                        ) terminated;
                        """,
                        terminator
                    );
                    cmd.Parameters.AddWithValue("lockName", "headless_testing_template:" + templateName);
                    var terminated = (long)(await cmd.ExecuteScalarAsync(ct))!;
                    terminated.Should().BeGreaterThanOrEqualTo(1);

                    throw new InvalidOperationException("migration failed after lock dropped");
                },
                AbortToken
            );

        // then
        try
        {
            await act.Should()
                .ThrowExactlyAsync<InvalidOperationException>()
                .WithMessage("migration failed after lock dropped");
        }
        finally
        {
            await _ExecuteAsync(
                fixture.AdminConnectionString,
                $"DROP DATABASE IF EXISTS \"{templateName}\" WITH (FORCE);"
            );
        }
    }

    [Fact]
    public async Task should_continue_evicting_and_return_template_when_an_unrelated_stale_template_cannot_be_dropped()
    {
        // given: create an older droppable stale template and a stale template we connect through so DROP fails with 55006.
        // Pad directly with CREATE DATABASE so earlier EnsureAsync calls do not evict them before the test runs.
        var droppableKey = "evict-drop-" + Guid.NewGuid().ToString("N");
        var stuckKey = "evict-stuck-" + Guid.NewGuid().ToString("N");
        var droppableName = PostgreSqlTemplateDatabase.NameFor(droppableKey);
        var stuckName = PostgreSqlTemplateDatabase.NameFor(stuckKey);
        var padNames = Enumerable
            .Range(0, PostgreSqlTemplateDatabase.MaxTemplates - 1)
            .Select(i => PostgreSqlTemplateDatabase.NameFor($"evict-pad-{i}-{Guid.NewGuid():N}"))
            .ToList();

        await _ExecuteAsync(fixture.AdminConnectionString, $"CREATE DATABASE \"{droppableName}\";");
        await _ExecuteAsync(fixture.AdminConnectionString, $"CREATE DATABASE \"{stuckName}\";");

        foreach (var padName in padNames)
        {
            await _ExecuteAsync(fixture.AdminConnectionString, $"CREATE DATABASE \"{padName}\";");
        }

        // Connect EnsureAsync using stuckName as the admin database so PostgreSQL refuses DROP DATABASE on stuckName (55006).
        var stuckAdminConnectionString = new NpgsqlConnectionStringBuilder(fixture.AdminConnectionString)
        {
            Database = stuckName,
        }.ToString();
        var newKey = "evict-new-" + Guid.NewGuid().ToString("N");

        try
        {
            // when
            var built = await PostgreSqlTemplateDatabase.EnsureAsync(
                stuckAdminConnectionString,
                newKey,
                (_, _) => Task.CompletedTask,
                AbortToken
            );

            // then
            built.Should().Be(PostgreSqlTemplateDatabase.NameFor(newKey));
            var databases = await _DatabasesAsync();
            databases.Should().Contain(built);
            databases.Should().NotContain(droppableName);
            databases.Should().Contain(stuckName);
        }
        finally
        {
            await _ExecuteAsync(
                fixture.AdminConnectionString,
                $"DROP DATABASE IF EXISTS \"{stuckName}\" WITH (FORCE);"
            );
            await _ExecuteAsync(
                fixture.AdminConnectionString,
                $"DROP DATABASE IF EXISTS \"{droppableName}\" WITH (FORCE);"
            );
            foreach (var padName in padNames)
            {
                await _ExecuteAsync(
                    fixture.AdminConnectionString,
                    $"DROP DATABASE IF EXISTS \"{padName}\" WITH (FORCE);"
                );
            }
        }
    }

    [Fact]
    public async Task should_keep_at_most_the_newest_templates_when_a_new_one_is_built()
    {
        // given
        var keys = Enumerable
            .Range(0, PostgreSqlTemplateDatabase.MaxTemplates + 2)
            .Select(i => $"evict-{i}-{Guid.NewGuid():N}")
            .ToList();

        // when
        foreach (var key in keys)
        {
            await PostgreSqlTemplateDatabase.EnsureAsync(
                fixture.AdminConnectionString,
                key,
                (_, _) => Task.CompletedTask,
                AbortToken
            );
        }

        // then
        var templates = (await _DatabasesAsync())
            .Where(name => name.StartsWith(PostgreSqlTemplateDatabase.Prefix, StringComparison.Ordinal))
            .ToList();
        templates.Should().HaveCount(PostgreSqlTemplateDatabase.MaxTemplates);
        templates
            .Should()
            .Contain(keys.TakeLast(PostgreSqlTemplateDatabase.MaxTemplates).Select(PostgreSqlTemplateDatabase.NameFor));
    }

    [Fact]
    public async Task should_clone_a_derived_database_from_the_configured_template_isolated_from_primary_and_drop_it_on_dispose()
    {
        // given
        var derived = fixture.DerivedDatabaseName("templated");

        // when: create from template (and prove idempotency on a second call)
        await fixture.CreateDatabaseFromTemplateAsync(derived, AbortToken);
        await fixture.CreateDatabaseFromTemplateAsync(derived, AbortToken);

        // then: derived database already holds the template schema and seed data
        var derivedConnectionString = fixture.ConnectionStringFor(derived);
        (await _ScalarAsync(derivedConnectionString, "SELECT count(*) FROM app.widgets;")).Should().Be(3L);

        // and: writes to the derived database stay isolated from the primary database
        await _ExecuteAsync(derivedConnectionString, "INSERT INTO app.widgets VALUES (4, 'derived-only');");
        (await _ScalarAsync(derivedConnectionString, "SELECT count(*) FROM app.widgets;")).Should().Be(4L);
        (await _ScalarAsync(fixture.ConnectionString, "SELECT count(*) FROM app.widgets;")).Should().Be(3L);

        // and: a foreign database name is rejected
        var foreignAct = () => fixture.CreateDatabaseFromTemplateAsync("not_owned_db", AbortToken);
        await foreignAct.Should().ThrowAsync<ArgumentException>().WithParameterName("database");

        // and: disposing a fixture drops its template-cloned derived database along with its primary database
        var standalone = new DisposableTemplatedFixture();
        await ((IAsyncLifetime)standalone).InitializeAsync();
        string standaloneDerived;
        string standalonePrimary;
        string adminConnectionString;

        try
        {
            standalonePrimary = standalone.DatabaseName;
            standaloneDerived = standalone.DerivedDatabaseName("worker");
            adminConnectionString = standalone.AdminConnectionString;

            await standalone.CreateDatabaseFromTemplateAsync(standaloneDerived, AbortToken);
            (await _ScalarAsync(standalone.ConnectionStringFor(standaloneDerived), "SELECT count(*) FROM app.widgets;"))
                .Should()
                .Be(3L);
        }
        finally
        {
            await standalone.DisposeAsync();
        }

        // Shared container stays up after standalone disposes, so we can confirm both databases were dropped.
        await using var check = new NpgsqlConnection(adminConnectionString);
        await check.OpenAsync(AbortToken);
        await using var cmd = new NpgsqlCommand("SELECT datname FROM pg_database WHERE datname = ANY(@names);", check);
        cmd.Parameters.AddWithValue("names", new[] { standalonePrimary, standaloneDerived });
        await using var reader = await cmd.ExecuteReaderAsync(AbortToken);
        (await reader.ReadAsync(AbortToken))
            .Should()
            .BeFalse("disposing the fixture drops both primary and derived databases");
    }

    [Fact]
    public async Task should_throw_when_cloning_a_derived_database_without_a_template_key()
    {
        // given
        var plain = new HeadlessPostgreSqlFixture();
        await ((IAsyncLifetime)plain).InitializeAsync();

        try
        {
            var derived = plain.DerivedDatabaseName("no_template");

            // when
            var act = () => plain.CreateDatabaseFromTemplateAsync(derived, AbortToken);

            // then
            await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*TemplateKey*");
        }
        finally
        {
            await plain.DisposeAsync();
        }
    }

    [Fact]
    public void should_name_templates_apart_from_owner_databases_and_by_key()
    {
        var name = PostgreSqlTemplateDatabase.NameFor("a");

        name.Should().MatchRegex("^hftpl_[0-9a-f]{24}$");
        name.Should().NotStartWith(TestDatabaseOwner.Prefix);
        PostgreSqlTemplateDatabase.NameFor("a").Should().Be(name);
        PostgreSqlTemplateDatabase.NameFor("b").Should().NotBe(name);
    }

    internal static async Task CreateSchemaAsync(string connectionString, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            CREATE SCHEMA app;
            CREATE TABLE app.widgets (id integer PRIMARY KEY, name text NOT NULL);
            INSERT INTO app.widgets VALUES (1, 'first'), (2, 'second'), (3, 'third');
            """,
            connection
        );
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static string _TemplateStateSql(string template)
    {
        return "SELECT 'template:' || datistemplate || ' allow_connections:' || datallowconn FROM pg_database "
            + $"WHERE datname = '{template}';";
    }

    private async Task<List<string>> _DatabasesAsync()
    {
        await using var connection = new NpgsqlConnection(fixture.AdminConnectionString);
        await connection.OpenAsync(AbortToken);
        await using var command = new NpgsqlCommand("SELECT datname FROM pg_database;", connection);
        await using var reader = await command.ExecuteReaderAsync(AbortToken);

        var names = new List<string>();

        while (await reader.ReadAsync(AbortToken))
        {
            names.Add(reader.GetString(0));
        }

        return names;
    }

    private async Task<object?> _ScalarAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(AbortToken);
#pragma warning disable CA2100 // False positive: the statement names only a database this test generated.
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        return await command.ExecuteScalarAsync(AbortToken);
    }

    private async Task _ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(AbortToken);
#pragma warning disable CA2100 // False positive: the statement names only a database this test generated.
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        await command.ExecuteNonQueryAsync(AbortToken);
    }

    private sealed class DisposableTemplatedFixture : HeadlessPostgreSqlFixture
    {
        protected override string TemplateKey => PostgreSqlTemplatedFixture.Key;

        protected override Task ProvisionTemplateAsync(string connectionString, CancellationToken cancellationToken) =>
            CreateSchemaAsync(connectionString, cancellationToken);
    }
}
