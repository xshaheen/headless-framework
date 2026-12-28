// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting.Schema;
using Headless.Search;
using Headless.Sql;
using Headless.Sql.PostgreSql;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class PostgreSqlArabicSearchSchemaTests : TestBase
{
    private const string _ConnectionString = "Host=localhost;Database=search;Username=postgres;Password=unused";

    // The snapshot is the review surface for a rule change: every edit to the V1 table shows here as SQL.
    [Fact]
    public async Task should_export_the_v1_function_step()
    {
        await using var provider = _Provider(options => options.ConnectionString = _ConnectionString);

        var script = provider.GetRequiredService<SchemaRunner>().ExportScript(PostgreSqlSchemaDialect.Instance);

        await Verify(script).UseDirectory("Snapshots");
    }

    [Fact]
    public async Task should_create_the_function_in_the_configured_schema()
    {
        await using var provider = _Provider(options =>
        {
            options.ConnectionString = _ConnectionString;
            options.Schema = "search";
        });

        var script = provider.GetRequiredService<SchemaRunner>().ExportScript(PostgreSqlSchemaDialect.Instance);

        script.Should().Contain("CREATE FUNCTION \"search\".ar_norm_v1(value text)");
        script.Should().Contain("n.nspname = 'search' AND p.proname = 'ar_norm_v1'");
        script.Should().NotContain("CREATE OR REPLACE");
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public async Task should_fail_options_validation_when_connection_string_is_blank(string connectionString)
    {
        await using var provider = _Provider(options => options.ConnectionString = connectionString);

        var act = () =>
            provider.GetRequiredService<IOptions<Headless.Search.PostgreSql.PostgreSqlSearchOptions>>().Value;

        act.Should().Throw<OptionsValidationException>().WithMessage("*connection string*");
    }

    [Fact]
    public async Task should_fail_options_validation_when_schema_is_not_an_identifier()
    {
        await using var provider = _Provider(options =>
        {
            options.ConnectionString = _ConnectionString;
            options.Schema = "bad schema";
        });

        var act = () =>
            provider.GetRequiredService<IOptions<Headless.Search.PostgreSql.PostgreSqlSearchOptions>>().Value;

        act.Should().Throw<OptionsValidationException>().WithMessage("*Schema*");
    }

    [Fact]
    public async Task should_bind_connection_string_and_schema_from_configuration()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection([
                new KeyValuePair<string, string?>("Search:ConnectionString", _ConnectionString),
                new KeyValuePair<string, string?>("Search:Schema", "search"),
            ])
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessSearch(setup => setup.UsePostgreSql(configuration.GetSection("Search")));
        await using var provider = services.BuildServiceProvider();

        var options = provider.GetRequiredService<IOptions<Headless.Search.PostgreSql.PostgreSqlSearchOptions>>().Value;

        options.ConnectionString.Should().Be(_ConnectionString);
        options.Schema.Should().Be("search");
    }

    [Fact]
    public async Task should_use_the_shared_connection_when_use_postgresql_has_no_arguments()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPostgreSqlSql(_ConnectionString);
        services.AddHeadlessSearch(setup => setup.UsePostgreSql());
        await using var provider = services.BuildServiceProvider();

        var options = provider.GetRequiredService<IOptions<Headless.Search.PostgreSql.PostgreSqlSearchOptions>>().Value;

        options.ConnectionString.Should().Be(_ConnectionString);
        options.Schema.Should().Be("headless");
    }

    [Fact]
    public async Task should_not_register_any_schema_contribution_when_only_use_postgresql_is_called()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessSearch(setup => setup.UsePostgreSql(_ConnectionString));
        await using var provider = services.BuildServiceProvider();

        provider.GetServices<SchemaContribution>().Should().BeEmpty();
    }

    [Fact]
    public async Task should_export_a_custom_search_rule_set_function_step()
    {
        var rules = new SearchRuleSetBuilder()
            .Output('a', 'z')
            .Output('-')
            .Map('A', 'a')
            .Map('e', 0x00E9)
            .Expand("ss", 0x00DF)
            .Delete(0x0300, 0x036F)
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessSearch(setup =>
            setup
                .UsePostgreSql(options =>
                {
                    options.ConnectionString = _ConnectionString;
                    options.Schema = "search";
                })
                .AddSearchFunction("LatinSearch", "1", "latin_norm_v1", rules)
        );
        await using var provider = services.BuildServiceProvider();

        var script = provider.GetRequiredService<SchemaRunner>().ExportScript(PostgreSqlSchemaDialect.Instance);

        script.Should().Contain("-- LatinSearch/1: Create latin_norm_v1.");
        script.Should().Contain("CREATE FUNCTION \"search\".\"latin_norm_v1\"(value text)");
        script.Should().Contain("n.nspname = 'search' AND p.proname = 'latin_norm_v1'");
        script.Should().NotContain("CREATE OR REPLACE");
    }

    [Fact]
    public void should_format_qualified_names_and_calls_for_custom_functions()
    {
        Headless
            .Search.PostgreSql.PostgreSqlSearchFunction.QualifiedName("headless", "latin_norm_v1")
            .Should()
            .Be("\"headless\".\"latin_norm_v1\"");
        Headless
            .Search.PostgreSql.PostgreSqlSearchFunction.QualifiedName(null, "latin_norm_v1")
            .Should()
            .Be("\"latin_norm_v1\"");
        Headless
            .Search.PostgreSql.PostgreSqlSearchFunction.Call("headless", "latin_norm_v1", "Title")
            .Should()
            .Be("\"headless\".\"latin_norm_v1\"(\"Title\")");
        Headless
            .Search.PostgreSql.PostgreSqlSearchFunction.Call(null, "latin_norm_v1", "Title")
            .Should()
            .Be("\"latin_norm_v1\"(\"Title\")");

        var blankSchema = () => Headless.Search.PostgreSql.PostgreSqlSearchFunction.QualifiedName(" ", "latin_norm_v1");
        var blankFn = () => Headless.Search.PostgreSql.PostgreSqlSearchFunction.QualifiedName("headless", " ");
        var blankColumn = () =>
            Headless.Search.PostgreSql.PostgreSqlSearchFunction.Call("headless", "latin_norm_v1", " ");

        blankSchema.Should().Throw<ArgumentException>().WithParameterName("schema");
        blankFn.Should().Throw<ArgumentException>().WithParameterName("functionName");
        blankColumn.Should().Throw<ArgumentException>().WithParameterName("column");
    }

    [Fact]
    public void should_check_argument_types_in_generated_function_ddl()
    {
        var rules = new SearchRuleSetBuilder().Output('a', 'z').Build();

        var sql = Headless.Search.PostgreSql.PostgreSqlSearchFunction.CreateSql("headless", "latin_norm_v1", rules);

        sql.Should().Contain("p.proargtypes = ARRAY['pg_catalog.text'::regtype]::oidvector");
    }

    [Theory]
    [InlineData("a_very_long_postgresql_search_function_name_that_exceeds_63_bytes_limit")]
    [InlineData("invalid-name")]
    [InlineData("1starts_with_digit")]
    public void should_reject_invalid_or_overlong_identifiers_in_create_sql_and_add_search_function(string invalidName)
    {
        var rules = new SearchRuleSetBuilder().Output('a', 'z').Build();

        var invalidFn = () =>
            Headless.Search.PostgreSql.PostgreSqlSearchFunction.CreateSql("headless", invalidName, rules);
        var invalidSchema = () =>
            Headless.Search.PostgreSql.PostgreSqlSearchFunction.CreateSql(invalidName, "latin_norm_v1", rules);
        var invalidSetup = () =>
        {
            var services = new ServiceCollection();
            services.AddHeadlessSearch(setup =>
                setup.UsePostgreSql(_ConnectionString).AddSearchFunction("LatinSearch", "1", invalidName, rules)
            );
        };

        invalidFn.Should().Throw<ArgumentException>().WithParameterName("functionName");
        invalidSchema.Should().Throw<ArgumentException>().WithParameterName("schema");
        invalidSetup.Should().Throw<ArgumentException>().WithParameterName("functionName");
    }

    private static ServiceProvider _Provider(Action<Headless.Search.PostgreSql.PostgreSqlSearchOptions> configure)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessSearch(setup => setup.UsePostgreSql(configure).AddArabicSearch());

        return services.BuildServiceProvider();
    }
}
