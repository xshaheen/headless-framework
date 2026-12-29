// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace Headless.Testing.Testcontainers;

/// <summary>
/// PostgreSQL test fixture on <see cref="TestImages.PostgreSql"/>, or the <see cref="Image"/> a subclass names, that gives
/// each fixture a database of its own.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="ConnectionString"/> points at <see cref="DatabaseName"/>, a database the fixture creates on start and
/// drops on dispose. Derive any further database from it with <see cref="DerivedDatabaseName"/> and create it with
/// <see cref="CreateDatabaseAsync"/>, so the fixture also drops it. Use <see cref="AdminConnectionString"/>
/// (the <c>postgres</c> database) only for server-level statements.
/// </para>
/// <para>
/// When <see cref="SharedTestContainers.IsEnabled"/> and <see cref="ShareContainer"/> are both true, every fixture
/// attaches to one long-lived PostgreSQL container instead of starting its own. The fixture holds a session advisory
/// lock while it lives, and a fixture that starts later drops the databases of any owner whose lock is free, so a
/// killed run leaves nothing behind for the next one.
/// </para>
/// <para>
/// Override <see cref="ConfigureContainer"/> only together with <see cref="ShareContainer"/> returning
/// <see langword="false"/>: a shared server keeps one configuration for every run.
/// </para>
/// <para>
/// Override <see cref="TemplateKey"/> and <see cref="ProvisionTemplateAsync"/> to start from a provisioned database
/// instead of an empty one. The server builds one template database per key, once across fixtures, processes, and
/// checkouts, and every fixture's database is a clone of it.
/// </para>
/// </remarks>
public class HeadlessPostgreSqlFixture : IAsyncLifetime
{
    // Several modules and their hosts share one server, each fixture with its own connection pools; the default of
    // 100 fails a start with 53300 long before memory runs short.
    private const string _MaxConnections = "max_connections=1000";

    private const string _Username = "postgres";
    private const string _Password = "postgres";

    private PostgreSqlContainer? _container;
    private PostgreSqlDatabaseOwnership? _ownership;
    private bool _shared;

    /// <summary>
    /// Gets whether this fixture may attach to the shared PostgreSQL container when sharing is on. Override it to
    /// return <see langword="false"/> for a fixture that stops, pauses, or reconfigures its server, or whose tests
    /// read server-wide state another run would disturb.
    /// </summary>
    protected virtual bool ShareContainer => true;

    /// <summary>
    /// Gets the image the fixture runs, <see cref="TestImages.PostgreSql"/> unless overridden. Override it for a
    /// server that needs extensions the default image lacks, such as PostGIS. The image is part of the shared
    /// container's name, so fixtures on different images share separate servers and never attach to each other's.
    /// </summary>
    /// <remarks>
    /// The image must keep the official <c>postgres</c> entrypoint: the fixture passes <c>-c max_connections</c> and
    /// sets the superuser through <c>POSTGRES_USER</c> and <c>POSTGRES_PASSWORD</c>.
    /// </remarks>
    protected virtual string Image => TestImages.PostgreSql;

    /// <summary>
    /// Gets the check that proves the container's published port reaches this container's server, by its
    /// <c>system_identifier</c>. Start a private container that a test stopped through its
    /// <see cref="PublishedPortCheck.StartAsync"/>, so a restart that lands on another host listener's port moves on.
    /// </summary>
    public PublishedPortCheck PortCheck { get; } =
        new(PostgreSqlBuilder.PostgreSqlPort, PublishedPortProbes.PostgreSqlSystemIdentifier(_Username, _Password));

    /// <summary>Gets the started container, for its host, mapped port, or command execution.</summary>
    public PostgreSqlContainer Container =>
        _container ?? throw new InvalidOperationException("The PostgreSQL fixture has not been initialized.");

    /// <summary>Gets the name of the database this fixture owns.</summary>
    public string DatabaseName => Ownership.OwnerId;

    /// <summary>Gets the connection string of the database this fixture owns.</summary>
    public string ConnectionString => ConnectionStringFor(DatabaseName);

    /// <summary>Gets a superuser connection string to the <c>postgres</c> database, for server-level statements only.</summary>
    public string AdminConnectionString => ConnectionStringFor("postgres");

    private PostgreSqlDatabaseOwnership Ownership =>
        _ownership ?? throw new InvalidOperationException("The PostgreSQL fixture has not been initialized.");

    /// <summary>Returns the connection string of <paramref name="database"/> on this fixture's server.</summary>
    public string ConnectionStringFor(string database)
    {
#pragma warning disable RS0030 // The one sanctioned call: it supplies host, port, and credentials, and the database is replaced.
        return new NpgsqlConnectionStringBuilder(Container.GetConnectionString()) { Database = database }.ToString();
#pragma warning restore RS0030
    }

    /// <summary>
    /// Returns the name of a further database this fixture owns, such as a second database a test needs beside
    /// <see cref="DatabaseName"/>. The fixture drops it on dispose once <see cref="CreateDatabaseAsync"/> created it.
    /// </summary>
    /// <param name="suffix">Lowercase letters, digits, and underscores that tell the database apart.</param>
    public string DerivedDatabaseName(string suffix)
    {
        return TestDatabaseOwner.Derived(DatabaseName, suffix);
    }

    /// <summary>Creates <paramref name="database"/>, a name from <see cref="DerivedDatabaseName"/>, unless it exists.</summary>
    public Task CreateDatabaseAsync(string database, CancellationToken cancellationToken = default)
    {
        return Ownership.CreateDatabaseAsync(database, cancellationToken);
    }

    /// <summary>
    /// Creates <paramref name="database"/>, a name from <see cref="DerivedDatabaseName"/>, as a clone of this
    /// fixture's <see cref="TemplateKey"/> template database unless it already exists. The fixture drops it on dispose.
    /// </summary>
    /// <param name="database">The derived database name returned by <see cref="DerivedDatabaseName"/>.</param>
    /// <param name="cancellationToken">Cancels the creation.</param>
    /// <exception cref="InvalidOperationException">
    /// The fixture has not been initialized, or <see cref="TemplateKey"/> is <see langword="null"/> or whitespace.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="database"/> does not belong to this fixture.
    /// </exception>
    public async Task CreateDatabaseFromTemplateAsync(string database, CancellationToken cancellationToken = default)
    {
        var ownership = Ownership;
        var templateKey = TemplateKey
            ?? throw new InvalidOperationException(
                $"{GetType().Name} has no TemplateKey configured; override TemplateKey and ProvisionTemplateAsync before calling {nameof(CreateDatabaseFromTemplateAsync)}."
            );

        if (string.IsNullOrWhiteSpace(templateKey))
        {
            throw new InvalidOperationException(
                $"{GetType().Name}.TemplateKey must be null or a non-empty key that changes with what ProvisionTemplateAsync builds."
            );
        }

        ownership.EnsureOwnsDatabase(database);

        await _WithTemplateRetryAsync(
                templateKey,
                async (template, ct) =>
                {
                    await ownership.CreateDatabaseAsync(database, template, ct).ConfigureAwait(false);
                    return true;
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Gets the key of the template database this fixture's database is cloned from, or <see langword="null"/> (the
    /// default) for an empty database. Change the key whenever what <see cref="ProvisionTemplateAsync"/> builds
    /// changes — for example by deriving it from the generated EF Core migration script and a seed version constant —
    /// rather than <see cref="System.Reflection.Module.ModuleVersionId"/>, which changes on every edit under
    /// deterministic builds and evicts other checkouts' templates. Fixtures that return the same key share one template.
    /// </summary>
    /// <remarks>
    /// The framework version is part of the template's identity, so a framework upgrade builds a new template without
    /// a key change.
    /// </remarks>
    protected virtual string? TemplateKey => null;

    /// <summary>
    /// Builds the template database's schema and seed data, such as running the application's migrations and seeders.
    /// Called only when <see cref="TemplateKey"/> is not <see langword="null"/> and no template exists yet for the key,
    /// under a server-wide lock, so one fixture builds it while the others wait.
    /// </summary>
    /// <param name="connectionString">
    /// The template database's connection string. Use it, not <see cref="ConnectionString"/>, which is not set yet.
    /// </param>
    /// <param name="cancellationToken">Cancels the provisioning.</param>
    /// <remarks>
    /// The template is cloned byte for byte, so build nothing that depends on the database's name or must differ per
    /// fixture. The fixture ends every session left in the template afterwards, so pooled connections need no cleanup.
    /// </remarks>
    protected virtual Task ProvisionTemplateAsync(string connectionString, CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    /// <summary>Adjusts a private container's builder, for a fixture whose <see cref="ShareContainer"/> is false.</summary>
    protected virtual PostgreSqlBuilder ConfigureContainer(PostgreSqlBuilder builder)
    {
        return builder;
    }

    /// <summary>
    /// Starts or attaches to the PostgreSQL container, then creates the fixture's database, cloned from the
    /// <see cref="TemplateKey"/> template when one is set.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// A fixture that shares its container also overrides <see cref="ConfigureContainer"/>, or
    /// <see cref="TemplateKey"/> is empty or whitespace.
    /// </exception>
    protected virtual async ValueTask InitializeAsync()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        _shared = SharedTestContainers.IsEnabled && ShareContainer;

        if (ShareContainer && _OverridesConfigureContainer())
        {
            throw new InvalidOperationException(
                $"{GetType().Name} overrides ConfigureContainer, so it must also return false from ShareContainer: a shared server keeps one configuration for every run."
            );
        }

        var templateKey = TemplateKey;

        if (templateKey is not null && string.IsNullOrWhiteSpace(templateKey))
        {
            throw new InvalidOperationException(
                $"{GetType().Name}.TemplateKey must be null or a non-empty key that changes with what ProvisionTemplateAsync builds."
            );
        }

        var image = Image;
        var sharedName = _shared ? SharedTestContainers.ContainerName("postgresql", image, _MaxConnections) : null;
        _container = await SharedTestContainers
            .StartAsync(
                sharedName,
                () => _Build(image, sharedName),
                async (container, ct) =>
                {
                    _container = container;

                    try
                    {
                        await PortCheck.VerifyAsync(container, allowRestart: !_shared, ct).ConfigureAwait(false);
                        _ownership = templateKey is null
                            ? await PostgreSqlDatabaseOwnership
                                .CreateAsync(() => AdminConnectionString, ct)
                                .ConfigureAwait(false)
                            : await _CreateFromTemplateAsync(templateKey, ct).ConfigureAwait(false);
                    }
                    catch
                    {
                        _container = null;
                        throw;
                    }
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    ValueTask IAsyncLifetime.InitializeAsync()
    {
        return InitializeAsync();
    }

    /// <summary>Disposes the fixture through <see cref="DisposeAsyncCore"/>.</summary>
    public async ValueTask DisposeAsync()
    {
        await DisposeAsyncCore().ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }

    /// <summary>Drops the fixture's databases on a shared container, or removes its private container with them.</summary>
    /// <remarks>A shared container is left running for the next fixture; disposing it would stop it under every other run.</remarks>
    protected virtual async ValueTask DisposeAsyncCore()
    {
        if (_ownership is not null)
        {
            // Removing a private container deletes its databases anyway, so its fixture skips the drop, which fails
            // when a test left the server stopped.
            if (_shared)
            {
                await _ownership.DisposeAsync().ConfigureAwait(false);
            }
            else
            {
                await _ownership.ReleaseLockAsync().ConfigureAwait(false);
            }
        }

        if (_container is not null && !_shared)
        {
            await _container.DisposeAsync().ConfigureAwait(false);
        }
    }

    private Task<PostgreSqlDatabaseOwnership> _CreateFromTemplateAsync(
        string templateKey,
        CancellationToken cancellationToken
    )
    {
        return _WithTemplateRetryAsync(
            templateKey,
            (template, ct) => PostgreSqlDatabaseOwnership.CreateAsync(() => AdminConnectionString, template, ct),
            cancellationToken
        );
    }

    private async Task<T> _WithTemplateRetryAsync<T>(
        string templateKey,
        Func<string, CancellationToken, Task<T>> clone,
        CancellationToken cancellationToken
    )
    {
        for (var attempt = 1; ; attempt++)
        {
            var template = await PostgreSqlTemplateDatabase
                .EnsureAsync(AdminConnectionString, templateKey, ProvisionTemplateAsync, cancellationToken)
                .ConfigureAwait(false);

            try
            {
                return await clone(template, cancellationToken).ConfigureAwait(false);
            }
            catch (PostgresException e)
                when (string.Equals(e.SqlState, PostgresErrorCodes.InvalidCatalogName, StringComparison.Ordinal)
                    && attempt < 3
                )
            {
                // Another process's build evicted this template between the readiness check and the clone; the next
                // attempt builds it again.
            }
        }
    }

    private PostgreSqlContainer _Build(string image, string? sharedName)
    {
        var builder = new PostgreSqlBuilder(image)
            .WithUsername(_Username)
            .WithPassword(_Password)
            .WithDatabase("postgres")
            .WithCommand("-c", _MaxConnections);

        builder = sharedName is not null
            ? SharedTestContainers.AsShared<PostgreSqlBuilder, PostgreSqlContainer>(builder, sharedName)
            : ConfigureContainer(builder);

        return builder.Build();
    }

    private bool _OverridesConfigureContainer()
    {
        var method = GetType()
            .GetMethod(
                nameof(ConfigureContainer),
                BindingFlags.Instance | BindingFlags.NonPublic,
                [typeof(PostgreSqlBuilder)]
            );

        return method is not null && method.DeclaringType != typeof(HeadlessPostgreSqlFixture);
    }
}
