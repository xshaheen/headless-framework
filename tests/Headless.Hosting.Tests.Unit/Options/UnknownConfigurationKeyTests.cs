// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text;
using FluentValidation;
using Headless.Authentication;
using Headless.Blobs.S3;
using Headless.Hosting;
using Headless.Messaging.Nats;
using Headless.RateLimiting;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.EnvironmentVariables;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Tests.Options;

public sealed class UnknownConfigurationKeyTests : TestBase
{
    [Fact]
    public async Task should_stop_startup_and_suggest_the_option_when_a_key_is_misspelled()
    {
        var failures = await _StartAsync(_BindNats, ("Headless:Messaging:Nats:Server", "nats://user:hunter2@broker"));

        failures
            .Should()
            .Equal(
                "Headless:Messaging:Nats has no option \"Server\" (from in-memory configuration). Did you mean \"Servers\"?"
            );
    }

    [Theory]
    [InlineData("Headless:Messging:Nats:Servers", "Headless", "Messging", "Messaging")]
    [InlineData("Headless:Blobs:S33:MaxBulkParallelism", "Headless:Blobs", "S33", "S3")]
    [InlineData("Headless:RateLimitting", "Headless", "RateLimitting", "RateLimiting")]
    public async Task should_stop_startup_when_a_section_name_is_misspelled(
        string key,
        string parent,
        string misspelled,
        string suggestion
    )
    {
        var failures = await _StartAsync(_BindNats, (key, "value"));

        failures
            .Should()
            .ContainSingle()
            .Which.Should()
            .StartWith($"{parent} has no section \"{misspelled}\"")
            .And.EndWith($"Did you mean \"{suggestion}\"?");
    }

    [Fact]
    public async Task should_suggest_nothing_when_no_name_is_near()
    {
        var failures = await _StartAsync(_BindNats, ("Headless:Messaging:Nats:Kubernetes", "value"));

        failures.Should().Equal("Headless:Messaging:Nats has no option \"Kubernetes\" (from in-memory configuration).");
    }

    [Fact]
    public async Task should_report_a_misspelled_required_key_beside_the_missing_value()
    {
        var failures = await _StartAsync(
            services => services.AddAttemptLimiter(),
            ("Headless:RateLimiting:SubjectKeys", new string('k', 32))
        );

        failures
            .Should()
            .Contain(failure => failure.Contains("'Headless:RateLimiting:SubjectKey'", StringComparison.Ordinal))
            .And.Contain(
                "Headless:RateLimiting has no option \"SubjectKeys\" (from in-memory configuration). Did you mean \"SubjectKey\"?"
            );
    }

    [Fact]
    public async Task should_report_the_problems_of_every_package_in_one_failure()
    {
        var failures = await _StartAsync(
            services =>
            {
                _BindNats(services);
                _BindS3(services);
            },
            ("Headless:Messaging:Nats:Server", "a"),
            ("Headless:Blobs:S3:CacheControls", "b")
        );

        failures.Should().HaveCount(2);
        failures[0].Should().Contain("\"CacheControls\"");
        failures[1].Should().Contain("\"Server\"");
    }

    [Fact]
    public async Task should_name_the_environment_variable_when_it_holds_the_unknown_key()
    {
        // given
        var environment = new EnvironmentVariablesConfigurationProvider("MYAPP_");
        var configuration = new ConfigurationRoot([environment]);

        // Creating the root loads the process environment and drops earlier values.
        environment.Set("Headless:Messaging:Nats:Server", "nats://broker");

        // when
        var failures = await _StartAsync(_BindNats, configuration);

        // then
        failures
            .Should()
            .Equal(
                "Headless:Messaging:Nats has no option \"Server\" (from environment variable MYAPP_Headless__Messaging__Nats__Server). Did you mean \"Servers\"?"
            );
    }

    [Theory]
    // A plain value, in another casing: configuration keys have none.
    [InlineData("headless:messaging:nats:SERVERS", "nats://broker:4222")]
    // The section of a package this host does not register.
    [InlineData("Headless:Messaging:Kafka:Servers", "broker:9092")]
    [InlineData("Headless:Jobs:Storage:Anything", "value")]
    [InlineData("Headless:Prefix", "wt1")]
    // A section nested in another feature's section.
    [InlineData("Headless:AuditLog:Storage:PostgreSql:Schema", "audit")]
    // Tools and shells set such a variable on their own, and it holds no section.
    [InlineData("Headless", "1")]
    // Everything outside the Headless root belongs to the application.
    [InlineData("MyApp:Server", "value")]
    [InlineData("Headles:Messaging", "value")]
    public async Task should_start_when_the_key_is_valid_or_not_ours(string key, string value)
    {
        var failures = await _StartAsync(_BindNats, (key, value));

        failures.Should().BeEmpty();
    }

    [Theory]
    [InlineData("MaxBulkParallelism", "4")]
    // A dictionary has free keys.
    [InlineData("PublicContainerBaseUrls:avatars", "https://cdn.example.com")]
    // A named instance has the keys of its section.
    [InlineData("invoices:MaxBulkParallelism", "4")]
    [InlineData("invoices:PublicContainerBaseUrls:avatars", "https://cdn.example.com")]
    public async Task should_start_when_a_blob_section_holds_a_valid_key(string key, string value)
    {
        var failures = await _StartAsync(_BindS3, ($"Headless:Blobs:S3:{key}", value));

        failures.Should().BeEmpty();
    }

    [Fact]
    public async Task should_stop_startup_when_a_named_instance_holds_an_unknown_key()
    {
        var failures = await _StartAsync(_BindS3, ("Headless:Blobs:S3:invoices:CacheControls", "no-store"));

        failures
            .Should()
            .Equal(
                "Headless:Blobs:S3:invoices has no option \"CacheControls\" (from in-memory configuration). Did you mean \"CacheControl\"?"
            );
    }

    [Fact]
    public async Task should_start_when_json_declares_an_empty_named_instance()
    {
        // given
        await using var json = new MemoryStream(
            Encoding.UTF8.GetBytes("""{ "Headless": { "Blobs": { "S3": { "invoices": {} } } } }""")
        );

        // when
        var failures = await _StartAsync(_BindS3, new ConfigurationBuilder().AddJsonStream(json).Build());

        // then
        failures.Should().BeEmpty();
    }

    [Fact]
    public async Task should_check_the_values_of_a_dictionary_without_a_setter()
    {
        (string, string)[] valid =
        [
            ("Headless:RateLimiting:SubjectKey", new string('k', 32)),
            ("Headless:RateLimiting:Purposes:login:Limit", "5"),
            ("Headless:RateLimiting:Purposes:login:Window", "00:01:00"),
        ];

        var accepted = await _StartAsync(_BindRateLimiting, valid);
        var refused = await _StartAsync(
            _BindRateLimiting,
            [.. valid, ("Headless:RateLimiting:Purposes:login:Windows", "00:01:00")]
        );

        accepted.Should().BeEmpty();
        refused
            .Should()
            .Equal(
                "Headless:RateLimiting:Purposes:login has no option \"Windows\" (from in-memory configuration). Did you mean \"Window\"?"
            );
    }

    [Fact]
    public async Task should_check_the_items_of_a_list()
    {
        // JwtTokenOptions has no section of its own, so the application chooses one outside the Headless root.
        (string, string)[] valid =
        [
            ("MyApp:Jwt:Issuer", "https://issuer.example.com"),
            ("MyApp:Jwt:Audiences:0", "api"),
            ("MyApp:Jwt:SigningKeys:0:KeyId", "2026-01"),
            ("MyApp:Jwt:AccountTypeAccessTokenLifetimes:staff", "00:05:00"),
        ];

        var accepted = await _StartAsync(_BindJwt, valid);
        var refused = await _StartAsync(_BindJwt, [.. valid, ("MyApp:Jwt:SigningKeys:0:KeyIdd", "2026-02")]);

        accepted.Should().BeEmpty();
        refused
            .Should()
            .Equal(
                "MyApp:Jwt:SigningKeys:0 has no option \"KeyIdd\" (from in-memory configuration). Did you mean \"KeyId\"?"
            );
    }

    [Fact]
    public async Task should_accept_the_keys_of_every_type_bound_to_one_section()
    {
        // given
        static void bindBoth(IServiceCollection services)
        {
            _BindNats(services);
            services.AddOptions<ApplicationOptions>().BindSection("Headless:Messaging:Nats");
        }

        // when
        var accepted = await _StartAsync(
            bindBoth,
            ("Headless:Messaging:Nats:Servers", "nats://broker"),
            ("Headless:Messaging:Nats:Region", "eu")
        );
        var refused = await _StartAsync(bindBoth, ("Headless:Messaging:Nats:Regions", "eu"));

        // then
        accepted.Should().BeEmpty();
        refused.Should().ContainSingle().Which.Should().EndWith("Did you mean \"Region\"?");
    }

    [Fact]
    public async Task should_not_check_the_options_type_of_an_application()
    {
        var failures = await _StartAsync(
            services => services.Configure<ApplicationOptions, ApplicationOptionsValidator>("MyApp"),
            ("MyApp:Region", "eu"),
            ("MyApp:Leftover", "value")
        );

        failures.Should().BeEmpty();
    }

    [Theory]
    [InlineData("Headless:HealthChecks:database:Enabled", "false")]
    [InlineData("Headless:HealthChecks:database:Tags:0", "live")]
    public async Task should_start_when_a_health_check_key_is_valid(string key, string value)
    {
        var failures = await _StartAsync(_BindNats, (key, value));

        failures.Should().BeEmpty();
    }

    [Fact]
    public async Task should_stop_startup_when_a_health_check_key_is_misspelled()
    {
        var failures = await _StartAsync(
            services =>
                services.AddHeadlessHealthCheck("database", static (builder, name, tags) =>
                    builder.AddCheck(name, () => HealthCheckResult.Healthy(), tags)
                ),
            ("Headless:HealthChecks:database:Enbaled", "false")
        );

        failures
            .Should()
            .Equal(
                "Headless:HealthChecks:database has no option \"Enbaled\" (from in-memory configuration). Did you mean \"Enabled\"?"
            );
    }

    [Fact]
    public async Task should_validate_when_the_container_has_no_configuration()
    {
        // given
        var services = new ServiceCollection();
        services.AddAttemptLimiter(options => options.SubjectKey = Convert.ToBase64String(new byte[32]));
        await using var provider = services.BuildServiceProvider();

        // when
        var act = () => provider.GetRequiredService<IAsyncStartupValidator>().ValidateAsync(AbortToken);

        // then
        await act.Should().NotThrowAsync();
    }

    private static void _BindNats(IServiceCollection services)
    {
        services.AddOptions<NatsMessagingOptions>().BindSection("Headless:Messaging:Nats");
    }

    private static void _BindS3(IServiceCollection services)
    {
        services.AddOptions<S3BlobStorageOptions>().BindSection("Headless:Blobs:S3");
    }

    private static void _BindRateLimiting(IServiceCollection services)
    {
        services.AddOptions<AttemptLimiterOptions>().BindSection("Headless:RateLimiting");
    }

    private static void _BindJwt(IServiceCollection services)
    {
        services.AddOptions<JwtTokenOptions>().BindSection("MyApp:Jwt");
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

    private sealed class ApplicationOptions
    {
        public string? Region { get; set; }
    }

    private sealed class ApplicationOptionsValidator : AbstractValidator<ApplicationOptions>;
}
