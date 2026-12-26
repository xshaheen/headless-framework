// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Notifications;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests;

public sealed class NotificationsConfigurationSchemaTests : TestBase
{
    [Fact]
    public async Task should_validate_notifications_schema_and_payloads()
    {
        NotificationsOptions.SectionPath.Should().Be("Headless:Notifications");

        var schemaPath = RepositoryFiles.FullPath("src/Headless.Notifications/ConfigurationSchema.json");
        var schemaJson = await File.ReadAllTextAsync(schemaPath, AbortToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Notifications")
            .GetProperty("properties");

        props.GetProperty("SendLeaseDuration").GetProperty("default").GetString().Should().Be("00:02:00");
        props.GetProperty("MaxAttempts").GetProperty("default").GetInt32().Should().Be(5);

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
                    "Notifications": {
                      "SendLeaseDuration": "00:03:00",
                      "MaxAttempts": 3,
                      "CallbackBaseUrl": "https://api.example.com/webhooks/notifications"
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();

        schema.Validate("""{ "Headless": { "Notifications": { "UnknownSetting": 1 } } }""").Should().NotBeEmpty();
    }

    [Fact]
    public void should_apply_option_configurations_in_call_order()
    {
        // given
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Notifications:SweepBatchSize"] = "30",
                    ["Headless:Notifications:MaxAttempts"] = "7",
                    ["Custom:Notifications:MaxAttempts"] = "9",
                    ["Custom:Factor"] = "2",
                }
            )
            .Build();

        // when
        using var provider = _Provider(configuration, setup =>
        {
            setup.ConfigureOptions(static o => o.SweepBatchSize = 20);
            setup.ConfigureOptions();
            setup.ConfigureOptions(configuration.GetSection("Custom:Notifications"));
            setup.ConfigureOptions(static o => o.SweepBatchSize += 1);
            setup.ConfigureOptions(
                static (o, sp) =>
                    o.SweepBatchSize *= sp.GetRequiredService<IConfiguration>().GetValue<int>("Custom:Factor")
            );
        });
        var options = provider.GetRequiredService<IOptions<NotificationsOptions>>().Value;

        // then - each call starts from the value the call before it left
        options.SweepBatchSize.Should().Be(62);
        options.MaxAttempts.Should().Be(9);
    }

    [Fact]
    public void should_report_configuration_key_when_a_bound_value_is_invalid()
    {
        // given
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Notifications:MaxAttempts"] = "0",
                    ["Custom:Notifications:SweepBatchSize"] = "0",
                }
            )
            .Build();
        using var canonical = _Provider(configuration, static setup => setup.ConfigureOptions());
        using var custom = _Provider(configuration, setup =>
            setup.ConfigureOptions(configuration.GetSection("Custom:Notifications"))
        );

        // when
        var canonicalAct = () => canonical.GetRequiredService<IOptions<NotificationsOptions>>().Value;
        var customAct = () => custom.GetRequiredService<IOptions<NotificationsOptions>>().Value;

        // then
        canonicalAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .ContainSingle(static f => f.Contains("Headless:Notifications:MaxAttempts", StringComparison.Ordinal));
        customAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .ContainSingle(static f => f.Contains("Custom:Notifications:SweepBatchSize", StringComparison.Ordinal));
    }

    private static ServiceProvider _Provider(
        IConfiguration configuration,
        Action<HeadlessNotificationsSetupBuilder> configure
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(configuration);
        services.AddHeadlessNotifications(setup =>
        {
            setup.UseInMemory();
            setup.UseMessagingDelivery();
            configure(setup);
        });

        return services.BuildServiceProvider();
    }
}
