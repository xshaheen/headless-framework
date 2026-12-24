// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.EntityFramework;
using Headless.Hosting;
using Headless.Testing.Testcontainers;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Tests;

/// <summary>
/// The template recipe the testing guide documents: the key is the context's migration script, generated without a
/// database, the template is built by the host's own deploy step, and a host that only verifies starts on the clone.
/// </summary>
public sealed class MigratedTemplateDatabaseTests(MigratedTemplatePostgreSqlFixture fixture)
    : TestBase,
        IClassFixture<MigratedTemplatePostgreSqlFixture>
{
    [Fact]
    public void should_key_the_template_by_every_migration_the_script_applies()
    {
        // when
        var key = MigratedTemplatePostgreSqlFixture.MigrationScript();

        // then: the script carries each migration's SQL, so an edit to a migration's body changes the key too.
        key.Should().Contain(CreateWidgets.Id).And.Contain(AddWidgetName.Id).And.Contain("widgets");
    }

    [Fact]
    public async Task should_start_a_host_that_only_verifies_on_a_clone_of_the_migrated_template()
    {
        // given: no deploy step runs, so the start fails if any migration is pending.
        using var host = MigratedTemplatePostgreSqlFixture.BuildHost(fixture.ConnectionString);

        // when
        await host.StartAsync(AbortToken);

        // then
        var status = await host.Services.GetServices<IResourceProvisioner>().Single().GetStatusAsync(AbortToken);
        status
            .Should()
            .Equal(new KeyValuePair<string, string>("applied", "2"), new KeyValuePair<string, string>("pending", "0"));
        await host.StopAsync(AbortToken);
    }

    [Fact]
    public async Task should_clone_from_a_template_the_server_marks_as_one()
    {
        // given
        await using var connection = new NpgsqlConnection(fixture.AdminConnectionString);
        await connection.OpenAsync(AbortToken);
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM pg_database WHERE datistemplate AND datname LIKE 'hftpl\\_%'",
            connection
        );

        // when
        var templates = (long)(await command.ExecuteScalarAsync(AbortToken))!;

        // then
        templates.Should().BePositive();
    }
}

[UsedImplicitly]
public sealed class MigratedTemplatePostgreSqlFixture : HeadlessPostgreSqlFixture
{
    // An application keys by the script alone. This fixture also tests the provisioner that builds the template, whose
    // version says nothing about its code in a local build.
    protected override string TemplateKey =>
        $"{typeof(HeadlessDbContextMigrationsServiceCollectionExtensions).Module.ModuleVersionId}\n{MigrationScript()}";

    protected override async Task ProvisionTemplateAsync(string connectionString, CancellationToken cancellationToken)
    {
        // The deploy step the application's own deployment runs, so the template holds what a provisioned database does.
        using var host = BuildHost(connectionString);
        await host.Services.ProvisionResourcesAsync(cancellationToken);
    }

    /// <summary>The whole migration script, which needs a provider but no connection.</summary>
    public static string MigrationScript()
    {
        using var context = new MigratedDbContext(
            _Options(new DbContextOptionsBuilder<MigratedDbContext>().UseNpgsql()).Options
        );

        return context.GetService<IMigrator>().GenerateScript();
    }

    public static IHost BuildHost(string connectionString)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddDbContext<MigratedDbContext>(options => _Options(options.UseNpgsql(connectionString)));
        builder.Services.AddDbContextMigrations<MigratedDbContext>();

        return builder.Build();
    }

    // The hand-written migrations carry no model snapshot.
    private static TBuilder _Options<TBuilder>(TBuilder builder)
        where TBuilder : DbContextOptionsBuilder
    {
        builder.ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning));

        return builder;
    }
}
