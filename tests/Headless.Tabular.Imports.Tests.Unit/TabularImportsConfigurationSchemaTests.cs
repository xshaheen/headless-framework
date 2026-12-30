// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text;
using System.Text.Json;
using Headless.Tabular;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests;

public sealed class TabularImportsConfigurationSchemaTests : TestBase
{
    [Fact]
    public async Task should_validate_tabular_imports_schema_and_payloads()
    {
        TabularImportsOptions.SectionPath.Should().Be("Headless:Tabular:Imports");

        var schemaPath = RepositoryFiles.FullPath("src/Headless.Tabular.Imports/ConfigurationSchema.json");
        var schemaJson = await File.ReadAllTextAsync(schemaPath, AbortToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Tabular")
            .GetProperty("properties")
            .GetProperty("Imports")
            .GetProperty("properties");

        props.GetProperty("ChunkSize").GetProperty("default").GetInt32().Should().Be(500);
        props.GetProperty("SweepInterval").GetProperty("default").GetString().Should().Be("00:15:00");

        foreach (var property in props.EnumerateObject())
        {
            property.Value.GetProperty("description").GetString().Should().NotBeNullOrWhiteSpace(property.Name);
        }

        var schema = await JsonSchema.FromJsonAsync(schemaJson, AbortToken);

        schema
            .Validate(
                """
                {
                  "Headless": {
                    "Tabular": {
                      "Imports": {
                        "ChunkSize": 250,
                        "ConfirmLeaseDuration": "00:10:00",
                        "DefaultConfirmMode": "Job",
                        "StalledConfirmTimeout": "1.00:00:00",
                        "SweepInterval": null
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();

        schema
            .Validate("""{ "Headless": { "Tabular": { "Imports": { "UnknownSetting": 1 } } } }""")
            .Should()
            .NotBeEmpty();
    }

    [Fact]
    public void should_apply_option_configurations_in_call_order()
    {
        // given
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Tabular:Imports:ChunkSize"] = "30",
                    ["Headless:Tabular:Imports:SweepBatchSize"] = "7",
                    ["Custom:Imports:SweepBatchSize"] = "9",
                }
            )
            .Build();

        // when
        using var provider = _Provider(configuration, tabular =>
        {
            tabular.Services.AddSingleton(new ChunkFactor(2));
            tabular.ConfigureOptions(static o => o.ChunkSize = 20);
            tabular.ConfigureOptions();
            tabular.ConfigureOptions(static o => o.ChunkSize += 1);
            tabular.ConfigureOptions(configuration.GetSection("Custom:Imports"));
            tabular.ConfigureOptions(static (o, sp) => o.ChunkSize *= sp.GetRequiredService<ChunkFactor>().Value);
        });
        var options = provider.GetRequiredService<IOptions<TabularImportsOptions>>().Value;

        // then - each call starts from the value the call before it left
        options.ChunkSize.Should().Be(62);
        options.SweepBatchSize.Should().Be(9);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("\"\"")]
    public void should_turn_the_sweep_off_when_configuration_clears_its_interval(string value)
    {
        // given - JSON writes null, and an environment variable can only write an empty value
        var json = $$"""{ "Headless": { "Tabular": { "Imports": { "SweepInterval": {{value}} } } } }""";
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        var configuration = new ConfigurationBuilder().AddJsonStream(stream).Build();

        // when
        using var provider = _Provider(configuration, static tabular => tabular.ConfigureOptions());

        // then
        provider.GetRequiredService<IOptions<TabularImportsOptions>>().Value.SweepInterval.Should().BeNull();
    }

    [Fact]
    public void should_report_configuration_key_when_a_bound_value_is_invalid()
    {
        // given
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Tabular:Imports:ChunkSize"] = "0",
                    ["Custom:Imports:SweepBatchSize"] = "0",
                }
            )
            .Build();
        using var canonical = _Provider(configuration, static tabular => tabular.ConfigureOptions());
        using var custom = _Provider(configuration, tabular =>
            tabular.ConfigureOptions(configuration.GetSection("Custom:Imports"))
        );

        // when
        var canonicalAct = () => canonical.GetRequiredService<IOptions<TabularImportsOptions>>().Value;
        var customAct = () => custom.GetRequiredService<IOptions<TabularImportsOptions>>().Value;

        // then
        canonicalAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .ContainSingle(static f => f.Contains("Headless:Tabular:Imports:ChunkSize", StringComparison.Ordinal));
        customAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .ContainSingle(static f => f.Contains("Custom:Imports:SweepBatchSize", StringComparison.Ordinal));
    }

    private static ServiceProvider _Provider(
        IConfiguration configuration,
        Action<HeadlessTabularImportsSetupBuilder> configure
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(configuration);
        services.AddHeadlessTabularImports(tabular =>
        {
            tabular.UseInMemory();
            configure(tabular);
        });

        return services.BuildServiceProvider();
    }

    private sealed record ChunkFactor(int Value);
}
