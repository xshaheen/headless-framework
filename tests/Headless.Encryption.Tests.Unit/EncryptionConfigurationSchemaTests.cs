// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Cryptography;
using System.Text.Json;
using Headless.Encryption;
using Headless.Encryption.PostgreSql;
using Headless.Encryption.SqlServer;
using Headless.Sql;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests;

public sealed class EncryptionConfigurationSchemaTests
{
    private readonly string _repoRoot = _FindRepoRoot();

    [Fact]
    public async Task should_validate_encryption_core_schema_defaults_and_payloads()
    {
        EncryptionOptions.SectionPath.Should().Be("Headless:Encryption");
        LocalKeyEncryptionKeyOptions.SectionPath.Should().Be("Headless:Encryption:LocalKey");

        var schemaPath = Path.Combine(_repoRoot, "src", "Headless.Encryption", "ConfigurationSchema.json");
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Encryption")
            .GetProperty("properties");

        props.GetProperty("KeyCacheDuration").GetProperty("default").GetString().Should().Be("01:00:00");
        props.GetProperty("KeyCacheSize").GetProperty("default").GetInt32().Should().Be(10000);

        var localKeyProps = props.GetProperty("LocalKey").GetProperty("properties");
        localKeyProps.GetProperty("ActiveKeyId").GetProperty("default").GetString().Should().Be("");

        foreach (var property in props.EnumerateObject())
        {
            property.Value.GetProperty("description").GetString().Should().NotBeNullOrWhiteSpace();
        }

        foreach (var property in localKeyProps.EnumerateObject())
        {
            property.Value.GetProperty("description").GetString().Should().NotBeNullOrWhiteSpace();
        }

        var schema = await JsonSchema.FromJsonAsync(schemaJson, TestContext.Current.CancellationToken);

        schema
            .Validate(
                """
                {
                  "Headless": {
                    "Encryption": {
                      "KeyCacheDuration": "00:15:00",
                      "KeyCacheSize": 2500,
                      "LocalKey": {
                        "ActiveKeyId": "2026-10",
                        "Keys": {
                          "2026-10": "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA="
                        }
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();

        schema.Validate("""{ "Headless": { "Encryption": { "KeyCacheSizee": 10 } } }""").Should().NotBeEmpty();
        schema
            .Validate("""{ "Headless": { "Encryption": { "LocalKey": { "ActiveKeyIdd": "v1" } } } }""")
            .Should()
            .NotBeEmpty();
    }

    [Theory]
    [InlineData(
        "Headless.Encryption.PostgreSql",
        PostgreSqlEncryptionKeyStoreOptions.SectionPath,
        "Headless:Encryption:PostgreSql",
        "PostgreSql",
        "encryption_keys",
        "encryption_scopes"
    )]
    [InlineData(
        "Headless.Encryption.SqlServer",
        SqlServerEncryptionKeyStoreOptions.SectionPath,
        "Headless:Encryption:SqlServer",
        "SqlServer",
        "EncryptionKeys",
        "EncryptionScopes"
    )]
    public async Task should_validate_encryption_relational_provider_schemas(
        string packageName,
        string actualSectionPath,
        string expectedSectionPath,
        string leafSegment,
        string expectedTableName,
        string expectedScopesTableName
    )
    {
        actualSectionPath.Should().Be(expectedSectionPath);

        var schemaPath = Path.Combine(_repoRoot, "src", packageName, "ConfigurationSchema.json");
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Encryption")
            .GetProperty("properties")
            .GetProperty(leafSegment)
            .GetProperty("properties");

        props.GetProperty("CommandTimeout").GetProperty("default").GetString().Should().Be("00:00:30");
        props.GetProperty("Schema").GetProperty("default").GetString().Should().Be("headless");
        props.GetProperty("TableName").GetProperty("default").GetString().Should().Be(expectedTableName);
        props.GetProperty("ScopesTableName").GetProperty("default").GetString().Should().Be(expectedScopesTableName);

        foreach (var property in props.EnumerateObject())
        {
            property.Value.GetProperty("description").GetString().Should().NotBeNullOrWhiteSpace();
        }

        var schema = await JsonSchema.FromJsonAsync(schemaJson, TestContext.Current.CancellationToken);

        schema
            .Validate(
                $$"""
                {
                  "Headless": {
                    "Encryption": {
                      "{{leafSegment}}": {
                        "ConnectionString": "Host=localhost;Database=keys",
                        "CommandTimeout": "00:01:00",
                        "Schema": "security",
                        "TableName": "{{expectedTableName}}",
                        "ScopesTableName": "{{expectedScopesTableName}}"
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();

        schema
            .Validate(
                $$"""
                {
                  "Headless": {
                    "Encryption": {
                      "{{leafSegment}}": {
                        "TableNamee": "bad"
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .NotBeEmpty();
    }

    [Fact]
    public void should_bind_encryption_options_local_key_and_postgresql_from_canonical_sections()
    {
        var keyBase64 = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Encryption:KeyCacheDuration"] = "00:20:00",
                    ["Headless:Encryption:KeyCacheSize"] = "250",
                    ["Headless:Encryption:LocalKey:ActiveKeyId"] = "k1",
                    ["Headless:Encryption:LocalKey:Keys:k1"] = keyBase64,
                    ["Headless:Encryption:PostgreSql:ConnectionString"] = "Host=localhost;Database=keys",
                    ["Headless:Encryption:PostgreSql:CommandTimeout"] = "00:01:00",
                    ["Headless:Encryption:PostgreSql:Schema"] = "security",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessEncryption(setup =>
        {
            setup.ConfigureOptions();
            setup.UseLocalKey();
            setup.UsePostgreSql();
        });

        using var provider = services.BuildServiceProvider();

        var core = provider.GetRequiredService<IOptions<EncryptionOptions>>().Value;
        core.KeyCacheDuration.Should().Be(TimeSpan.FromMinutes(20));
        core.KeyCacheSize.Should().Be(250);

        var local = provider.GetRequiredService<IOptions<LocalKeyEncryptionKeyOptions>>().Value;
        local.ActiveKeyId.Should().Be("k1");
        local.Keys["k1"].Should().Be(keyBase64);

        var pg = provider.GetRequiredService<IOptions<PostgreSqlEncryptionKeyStoreOptions>>().Value;
        pg.ConnectionString.Should().Be("Host=localhost;Database=keys");
        pg.CommandTimeout.Should().Be(TimeSpan.FromMinutes(1));
        pg.Schema.Should().Be("security");
    }

    [Fact]
    public void should_bind_encryption_options_via_iconfiguration_and_sql_server_with_shared_connection_fallback()
    {
        var keyBase64 = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Custom:Encryption:KeyCacheSize"] = "512",
                    ["Headless:Encryption:SqlServer:CommandTimeout"] = "00:00:45",
                    ["Headless:Encryption:SqlServer:Schema"] = "sec",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton(new CacheDurationHolder(TimeSpan.FromMinutes(12)));
        services.AddSqlServerSql("Server=localhost;Database=shared");
        services.AddHeadlessEncryption(setup =>
        {
            setup.ConfigureOptions(configuration.GetSection("Custom:Encryption"));
            setup.ConfigureOptions(
                (options, sp) => options.KeyCacheDuration = sp.GetRequiredService<CacheDurationHolder>().Duration
            );
            setup.UseLocalKey(options =>
            {
                options.Keys["k1"] = keyBase64;
                options.ActiveKeyId = "k1";
            });
            setup.UseSqlServer();
        });

        using var provider = services.BuildServiceProvider();

        var core = provider.GetRequiredService<IOptions<EncryptionOptions>>().Value;
        core.KeyCacheSize.Should().Be(512);
        core.KeyCacheDuration.Should().Be(TimeSpan.FromMinutes(12));

        var sql = provider.GetRequiredService<IOptions<SqlServerEncryptionKeyStoreOptions>>().Value;
        sql.ConnectionString.Should().Be("Server=localhost;Database=shared");
        sql.CommandTimeout.Should().Be(TimeSpan.FromSeconds(45));
        sql.Schema.Should().Be("sec");
    }

    [Fact]
    public void should_reject_parameterless_configure_options_inside_keep_previous_key_encryption_key()
    {
        var services = new ServiceCollection();
        var act = () =>
            services.AddHeadlessEncryption(setup =>
            {
                setup.UsePostgreSql("Host=localhost;Database=keys");
                setup.UseLocalKey();
                setup.KeepPreviousKeyEncryptionKey(previous => previous.ConfigureOptions());
            });

        act.Should().Throw<InvalidOperationException>().WithMessage("*KeepPreviousKeyEncryptionKey*");
    }

    [Fact]
    public void should_report_key_aware_validation_errors_and_preserve_bare_di_behavior()
    {
        var invalidConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Encryption:KeyCacheSize"] = "0",
                    ["Headless:Encryption:LocalKey:ActiveKeyId"] = "missing",
                    ["Headless:Encryption:PostgreSql:CommandTimeout"] = "00:00:00",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(invalidConfig);
        services.AddHeadlessEncryption(setup =>
        {
            setup.ConfigureOptions();
            setup.UseLocalKey();
            setup.UsePostgreSql();
        });

        using var provider = services.BuildServiceProvider();

        var coreAct = () => provider.GetRequiredService<IOptions<EncryptionOptions>>().Value;
        coreAct.Should().Throw<OptionsValidationException>().WithMessage("*Headless:Encryption:KeyCacheSize*");

        var localAct = () => provider.GetRequiredService<IOptions<LocalKeyEncryptionKeyOptions>>().Value;
        localAct.Should().Throw<OptionsValidationException>().WithMessage("*Headless:Encryption:LocalKey:ActiveKeyId*");

        var pgAct = () => provider.GetRequiredService<IOptions<PostgreSqlEncryptionKeyStoreOptions>>().Value;
        pgAct
            .Should()
            .Throw<OptionsValidationException>()
            .WithMessage("*Headless:Encryption:PostgreSql:ConnectionString*")
            .WithMessage("*Headless:Encryption:PostgreSql:CommandTimeout*");

        var bareServices = new ServiceCollection();
        bareServices.AddHeadlessEncryption(setup =>
        {
            setup.UseLocalKey();
            setup.UsePostgreSql();
        });
        using var bareProvider = bareServices.BuildServiceProvider();
        var bareAct = () => bareProvider.GetRequiredService<IOptions<PostgreSqlEncryptionKeyStoreOptions>>().Value;
        bareAct.Should().Throw<InvalidOperationException>().WithMessage("*AddPostgreSqlSql(connectionString)*");

        var bareSqlServices = new ServiceCollection();
        bareSqlServices.AddHeadlessEncryption(setup =>
        {
            setup.UseLocalKey();
            setup.UseSqlServer();
        });
        using var bareSqlProvider = bareSqlServices.BuildServiceProvider();
        var bareSqlAct = () => bareSqlProvider.GetRequiredService<IOptions<SqlServerEncryptionKeyStoreOptions>>().Value;
        bareSqlAct.Should().Throw<InvalidOperationException>().WithMessage("*AddSqlServerSql(connectionString)*");

        var invalidSqlConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Encryption:SqlServer:CommandTimeout"] = "00:00:00",
                }
            )
            .Build();
        var invalidSqlServices = new ServiceCollection();
        invalidSqlServices.AddSingleton<IConfiguration>(invalidSqlConfig);
        invalidSqlServices.AddHeadlessEncryption(setup =>
        {
            setup.UseLocalKey();
            setup.UseSqlServer();
        });
        using var invalidSqlProvider = invalidSqlServices.BuildServiceProvider();
        var invalidSqlAct = () =>
            invalidSqlProvider.GetRequiredService<IOptions<SqlServerEncryptionKeyStoreOptions>>().Value;
        invalidSqlAct
            .Should()
            .Throw<OptionsValidationException>()
            .WithMessage("*Headless:Encryption:SqlServer:ConnectionString*")
            .WithMessage("*Headless:Encryption:SqlServer:CommandTimeout*");
    }

    [Fact]
    public void should_fail_fast_when_encryption_connection_string_is_explicitly_blank_and_support_reload()
    {
        var keyBase64 = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var blankConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Encryption:LocalKey:ActiveKeyId"] = "k1",
                    ["Headless:Encryption:LocalKey:Keys:k1"] = keyBase64,
                    ["Headless:Encryption:PostgreSql:ConnectionString"] = "",
                }
            )
            .Build();

        var blankServices = new ServiceCollection();
        blankServices.AddSingleton<IConfiguration>(blankConfig);
        blankServices.AddPostgreSqlSql("Host=localhost;Database=shared");
        blankServices.AddHeadlessEncryption(setup =>
        {
            setup.UseLocalKey();
            setup.UsePostgreSql();
        });

        using var blankProvider = blankServices.BuildServiceProvider();
        var blankAct = () => blankProvider.GetRequiredService<IOptions<PostgreSqlEncryptionKeyStoreOptions>>().Value;
        blankAct
            .Should()
            .Throw<OptionsValidationException>()
            .WithMessage("*Headless:Encryption:PostgreSql:ConnectionString*");

        var reloadConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Encryption:LocalKey:ActiveKeyId"] = "k1",
                    ["Headless:Encryption:LocalKey:Keys:k1"] = keyBase64,
                    ["Headless:Encryption:PostgreSql:CommandTimeout"] = "00:00:45",
                }
            )
            .Build();

        var reloadServices = new ServiceCollection();
        reloadServices.AddSingleton<IConfiguration>(reloadConfig);
        reloadServices.AddPostgreSqlSql("Host=localhost;Database=shared");
        reloadServices.AddHeadlessEncryption(setup =>
        {
            setup.UseLocalKey();
            setup.UsePostgreSql();
        });

        using var reloadProvider = reloadServices.BuildServiceProvider();
        var monitor = reloadProvider.GetRequiredService<IOptionsMonitor<PostgreSqlEncryptionKeyStoreOptions>>();
        monitor.CurrentValue.CommandTimeout.Should().Be(TimeSpan.FromSeconds(45));

        reloadConfig["Headless:Encryption:PostgreSql:CommandTimeout"] = "00:02:00";
        reloadConfig.Reload();
        monitor.CurrentValue.CommandTimeout.Should().Be(TimeSpan.FromMinutes(2));
    }

    private sealed record CacheDurationHolder(TimeSpan Duration);

    private static string _FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "headless-framework.slnx")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException($"Could not locate repository root above '{AppContext.BaseDirectory}'.");
    }
}
