// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.InteropServices;
using FluentValidation;
using Headless.Hosting;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.EnvironmentVariables;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Tests.Options;

// The test project carries the product name of the Headless packages, so the check reads the options types below.
public sealed class UnknownConfigurationKeyTests : TestBase
{
    [Fact]
    public async Task should_stop_startup_when_a_key_is_misspelled()
    {
        var failures = await _StartAsync(_BindBroker, ("Headless:Broker:Server", "amqp://user:hunter2@broker"));

        failures.Should().Equal("Headless:Broker has no option \"Server\" (from in-memory configuration).");
    }

    [Fact]
    public async Task should_name_the_environment_variable_when_it_holds_the_unknown_key()
    {
        // given
        var environment = new EnvironmentVariablesConfigurationProvider("MYAPP_");
        var configuration = new ConfigurationRoot([environment]);

        // Creating the root loads the process environment and drops earlier values.
        environment.Set("Headless:Broker:Server", "amqp://broker");

        // when
        var failures = await _StartAsync(_BindBroker, configuration);

        // then
        failures
            .Should()
            .Equal(
                "Headless:Broker has no option \"Server\" (from environment variable MYAPP_Headless__Broker__Server)."
            );
    }

    [Theory]
    [InlineData("Headless:Broker:Retry:Atempts", "Headless:Broker:Retry", "Atempts")]
    [InlineData("Headless:Broker:Limit:Maximun", "Headless:Broker:Limit", "Maximun")]
    [InlineData("Headless:Broker:Queues:0:Nme", "Headless:Broker:Queues:0", "Nme")]
    [InlineData("Headless:Broker:Routes:orders:Nme", "Headless:Broker:Routes:orders", "Nme")]
    [InlineData("Headless:Broker:Groups:eu:0:Nme", "Headless:Broker:Groups:eu:0", "Nme")]
    public async Task should_stop_startup_when_a_nested_key_is_misspelled(string key, string section, string unknown)
    {
        var failures = await _StartAsync(_BindBroker, (key, "value"));

        failures.Should().Equal($"{section} has no option \"{unknown}\" (from in-memory configuration).");
    }

    [Theory]
    [InlineData(nameof(BrokerOptions.IsSecure))]
    [InlineData(nameof(BrokerOptions.TenantRequired))]
    [InlineData(nameof(BrokerOptions.DefaultServers))]
    public async Task should_stop_startup_when_only_code_can_set_the_value(string option)
    {
        var failures = await _StartAsync(_BindBroker, ($"Headless:Broker:{option}", "true"));

        failures.Should().Equal($"Headless:Broker has no option \"{option}\" (from in-memory configuration).");
    }

    [Fact]
    public async Task should_stop_startup_when_the_name_of_a_list_is_misspelled()
    {
        var failures = await _StartAsync(_BindBroker, ("Headless:Broker:Tag:0", "eu"));

        failures.Should().Equal("Headless:Broker has no option \"Tag\".");
    }

    [Fact]
    public async Task should_report_every_unknown_key_beside_a_missing_required_value()
    {
        var failures = await _StartAsync(
            static services => services.Configure<BrokerOptions, BrokerOptionsValidator>("Headless:Broker"),
            ("Headless:Broker:Server", "amqp://broker"),
            ("Headless:Broker:Regions", "eu")
        );

        failures.Should().HaveCount(3);
        failures.Should().ContainSingle(failure => failure.Contains("'Headless:Broker:Servers'"));
        failures.Should().ContainSingle(failure => failure.Contains("no option \"Server\""));
        failures.Should().ContainSingle(failure => failure.Contains("no option \"Regions\""));
    }

    [Theory]
    // Configuration keys have no casing.
    [InlineData("headless:broker:SERVERS")]
    [InlineData("Headless:Broker:Retry:Attempts")]
    [InlineData("Headless:Broker:Tags:0")]
    [InlineData("Headless:Broker:Queues:0:Name")]
    [InlineData("Headless:Broker:Modes:0")]
    // The binder passes this one to the constructor.
    [InlineData("Headless:Broker:Qos:Prefetch")]
    // A dictionary has free keys.
    [InlineData("Headless:Broker:Routes:orders:Name")]
    [InlineData("Headless:Broker:Labels:region")]
    // The name the binder reads instead of the property's.
    [InlineData("Headless:Broker:Renamed")]
    // A named instance, or the section of another package.
    [InlineData("Headless:Broker:invoices:Servers")]
    // Sections this host does not bind: hosts share configuration files.
    [InlineData("Headless:Messaging:Kafka:Servers")]
    [InlineData("MyApp:Server")]
    public async Task should_start_when_the_key_is_valid_or_belongs_to_another_section(string key)
    {
        var failures = await _StartAsync(_BindBroker, (key, "1"));

        failures.Should().BeEmpty();
    }

    [Fact]
    public async Task should_check_a_named_instance_that_the_host_binds()
    {
        var failures = await _StartAsync(
            static services => services.AddOptions<BrokerOptions>("invoices").BindSection("Headless:Broker:invoices"),
            ("Headless:Broker:invoices:Server", "amqp://broker"),
            ("Headless:Broker:archive:Server", "amqp://broker")
        );

        failures.Should().Equal("Headless:Broker:invoices has no option \"Server\" (from in-memory configuration).");
    }

    [Theory]
    [InlineData("Headless:Broker")]
    // The options bound to the outer section hold the ones of this section.
    [InlineData("Headless:Broker:Retry")]
    public async Task should_accept_the_keys_of_every_type_bound_to_one_section(string section)
    {
        // given: the options of .NET stand for the ones an application declares
        void bindBoth(IServiceCollection services)
        {
            _BindBroker(services);
            services.AddOptions<HostOptions>().BindSection(section);
        }

        // when
        var accepted = await _StartAsync(bindBoth, ($"{section}:ShutdownTimeout", "00:00:05"));
        var refused = await _StartAsync(bindBoth, ($"{section}:ShutdownTimeouts", "00:00:05"));

        // then
        accepted.Should().BeEmpty();
        refused.Should().ContainSingle();
    }

    [Fact]
    public async Task should_accept_the_keys_of_a_type_validated_with_data_annotations()
    {
        // given
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection([KeyValuePair.Create("Headless:Broker:ShutdownTimeout", (string?)"00:00:05")])
            .Build();

        // when
        var failures = await _StartAsync(
            services =>
            {
                _BindBroker(services);
                services.ConfigureWithValidateDataAnnotation<HostOptions>(
                    configuration.GetSection("Headless:Broker"),
                    validation: null
                );
            },
            configuration
        );

        // then
        failures.Should().BeEmpty();
    }

    [Fact]
    public async Task should_not_check_the_options_of_an_application()
    {
        var failures = await _StartAsync(
            static services => services.AddOptions<HostOptions>().BindSection("MyApp"),
            ("MyApp:Leftover", "value")
        );

        failures.Should().BeEmpty();
    }

    [Theory]
    [InlineData("database")]
    // The name of a check can hold the configuration delimiter, such as one built from a tenant's id.
    [InlineData("tenant:eu")]
    public async Task should_check_the_keys_of_a_registered_health_check(string check)
    {
        // given
        void addCheck(IServiceCollection services)
        {
            services.AddHeadlessHealthCheck(check, static (builder, name, tags) =>
                builder.AddCheck(name, () => HealthCheckResult.Healthy(), tags)
            );
        }

        // when
        var accepted = await _StartAsync(addCheck, ($"Headless:HealthChecks:{check}:Enabled", "false"));
        var refused = await _StartAsync(addCheck, ($"Headless:HealthChecks:{check}:Enbaled", "false"));

        // then
        accepted.Should().BeEmpty();
        refused
            .Should()
            .Equal($"Headless:HealthChecks:{check} has no option \"Enbaled\" (from in-memory configuration).");
    }

    [Fact]
    public async Task should_validate_when_the_container_has_no_configuration()
    {
        // given
        var services = new ServiceCollection();
        services.AddOptions<BrokerOptions>().BindOptionalSection("Headless:Broker");
        await using var provider = services.BuildServiceProvider();

        // when
        var act = () => provider.GetRequiredService<IAsyncStartupValidator>().ValidateAsync(AbortToken);

        // then
        await act.Should().NotThrowAsync();
    }

    private static void _BindBroker(IServiceCollection services)
    {
        services.AddOptions<BrokerOptions>().BindSection("Headless:Broker");
    }

    private Task<IReadOnlyList<string>> _StartAsync(
        Action<IServiceCollection> register,
        params (string Key, string Value)[] values
    )
    {
        var pairs = values.Select(value => KeyValuePair.Create(value.Key, (string?)value.Value));

        return _StartAsync(register, new ConfigurationBuilder().AddInMemoryCollection(pairs).Build());
    }

    /// <summary>Starts a host and returns the messages of its failed options validation; empty when it started.</summary>
    private async Task<IReadOnlyList<string>> _StartAsync(
        Action<IServiceCollection> register,
        IConfigurationRoot configuration
    )
    {
        var builder = Host.CreateEmptyApplicationBuilder(settings: null);
        builder.Services.AddSingleton<IConfiguration>(configuration);
        register(builder.Services);
        using var host = builder.Build();

        try
        {
            await host.StartAsync(AbortToken);
        }
        catch (OptionsValidationException exception)
        {
            return [.. exception.Failures];
        }
        catch (AggregateException exception)
        {
            return
            [
                .. exception.InnerExceptions.Cast<OptionsValidationException>().SelectMany(inner => inner.Failures),
            ];
        }

        await host.StopAsync(AbortToken);

        return [];
    }

    private sealed class BrokerOptions
    {
        public static string DefaultServers { get; } = "amqp://localhost";

        public string? Servers { get; set; }

        public bool IsSecure => Servers?.StartsWith("amqps:", StringComparison.Ordinal) is true;

        public bool TenantRequired { get; internal set; }

        public RetryOptions Retry { get; } = new();

        public LimitOptions? Limit { get; set; }

        public List<string> Tags { get; } = [];

        public List<RouteOptions> Queues { get; } = [];

        public Dictionary<string, RouteOptions> Routes { get; } = [with(StringComparer.Ordinal)];

        public Dictionary<string, List<RouteOptions>> Groups { get; } = [with(StringComparer.Ordinal)];

        public LabelDictionary Labels { get; } = [];

        public BrokerMode[] Modes { get; set; } = [];

        public QosOptions? Qos { get; set; }

        [ConfigurationKeyName("Renamed")]
        public string? Original { get; set; }
    }

    private sealed class RetryOptions
    {
        public int Attempts { get; set; }
    }

    [StructLayout(LayoutKind.Auto)]
    private struct LimitOptions
    {
        public int Maximum { get; set; }
    }

    private sealed class RouteOptions
    {
        public string? Name { get; set; }
    }

    private sealed class LabelDictionary : Dictionary<string, string>;

    private enum BrokerMode
    {
        Durable,
        Fast,
    }

    private sealed class QosOptions(int prefetch)
    {
        public int Prefetch { get; } = prefetch;
    }

    private sealed class BrokerOptionsValidator : AbstractValidator<BrokerOptions>
    {
        public BrokerOptionsValidator()
        {
            RuleFor(options => options.Servers).NotEmpty();
        }
    }
}
