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

    [Theory]
    // The host binds nothing to the section around the misspelled name. It may even register the feature, because a
    // feature binds its shared section only on request.
    [InlineData("Headless:Coordination:Postgre:ConnectionString", "Headless:Coordination")]
    [InlineData("Headless:Messaging:Storage:Postgre:Schema", "Headless:Messaging:Storage")]
    [InlineData("Headless:Features:Storage:Postgre:Schema", "Headless:Features:Storage")]
    public async Task should_stop_startup_when_a_name_inside_an_unbound_section_is_misspelled(string key, string parent)
    {
        var failures = await _StartAsync(_BindNats, (key, "value"));

        failures.Should().Equal($"{parent} has no section \"Postgre\" (from in-memory configuration).");
    }

    [Fact]
    public async Task should_stop_startup_when_a_misspelled_name_stands_two_levels_below_a_bound_section()
    {
        var failures = await _StartAsync(
            services => services.AddOptions<NatsMessagingOptions>().BindSection("Headless:Features"),
            ("Headless:Features:Storage:Postgre:Schema", "value")
        );

        failures.Should().Equal("Headless:Features:Storage has no section \"Postgre\" (from in-memory configuration).");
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
    // Beside such nested sections: a plain value, an option with keys of its own, and a named instance.
    [InlineData("Headless:Coordination:ClusterName", "orders")]
    [InlineData("Headless:Coordination:Endpoints:http", "https://node-1")]
    [InlineData("Headless:RateLimiting:login:KeyPrefix", "login")]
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
    public async Task should_start_when_a_named_instance_surrounds_the_section_of_another()
    {
        var failures = await _StartAsync(
            services =>
            {
                _BindS3(services);
                services.AddOptions<S3BlobStorageOptions>("eu:invoices").BindSection("Headless:Blobs:S3:eu:invoices");
            },
            ("Headless:Blobs:S3:eu:MaxBulkParallelism", "4"),
            ("Headless:Blobs:S3:eu:invoices:MaxBulkParallelism", "8")
        );

        failures.Should().BeEmpty();
    }

    [Fact]
    public async Task should_start_when_the_host_binds_only_one_of_the_named_instances()
    {
        // The other instance belongs to a host that shares the file.
        var failures = await _StartAsync(
            services => services.AddOptions<S3BlobStorageOptions>("invoices").BindSection("Headless:Blobs:S3:invoices"),
            ("Headless:Blobs:S3:invoices:MaxBulkParallelism", "4"),
            ("Headless:Blobs:S3:archive:MaxBulkParallelism", "8")
        );

        failures.Should().BeEmpty();
    }

    [Fact]
    public async Task should_start_when_a_named_instance_has_the_name_of_an_option()
    {
        var failures = await _StartAsync(_BindS3, ("Headless:Blobs:S3:CacheControl:MaxBulkParallelism", "4"));

        failures.Should().BeEmpty();
    }

    [Theory]
    [InlineData("Headless:Messaging:Nats", "Servers", "0")]
    [InlineData("Headless:Blobs:S3", "MaxBulkParallelism", "Value")]
    public async Task should_stop_startup_when_an_option_of_one_value_holds_keys(
        string section,
        string option,
        string key
    )
    {
        var failures = await _StartAsync(
            services =>
            {
                _BindNats(services);
                _BindS3(services);
            },
            ($"{section}:{option}:{key}", "4")
        );

        failures.Should().Equal($"{section}:{option} has no option \"{key}\" (from in-memory configuration).");
    }

    [Theory]
    // The binder fills the object a property holds, although the property has no setter.
    [InlineData("Filled:Region")]
    [InlineData("FilledShape:Region")]
    [InlineData("Names:0")]
    // It passes keys to the constructor of a type that has no other, by the parameter's name.
    [InlineData("Constructed:region")]
    [InlineData("Items:0:region")]
    [InlineData("Array:0:region")]
    // An empty name falls back to the property's, and a name can hold the delimiter.
    [InlineData("Unnamed")]
    [InlineData("Deep:Region")]
    public async Task should_start_when_the_binder_reads_the_key(string key)
    {
        // given
        var configuration = _Configure(($"Headless:Messaging:Nats:{key}", "eu"));

        // when
        var failures = await _StartAsync(_BindShapes, configuration);

        // then
        failures.Should().BeEmpty();
        _ReadShapes(configuration).Should().Contain("eu");
    }

    [Theory]
    // The binder cannot set a value the type computes, so the key has no effect.
    [InlineData("Computed")]
    [InlineData("Hidden")]
    [InlineData("FixedArray")]
    [InlineData("FixedList")]
    [InlineData("FixedMap")]
    [InlineData("FixedStruct")]
    public async Task should_stop_startup_when_the_binder_cannot_set_the_property(string key)
    {
        // given
        var configuration = _Configure(($"Headless:Messaging:Nats:{key}", "eu"));

        // when
        var failures = await _StartAsync(_BindShapes, configuration);

        // then
        failures.Should().Equal($"Headless:Messaging:Nats has no option \"{key}\" (from in-memory configuration).");
        _ReadShapes(configuration).Should().NotContain("eu");
    }

    [Fact]
    public async Task should_stop_startup_when_only_the_constructor_of_a_struct_has_the_key()
    {
        // given: the binder creates a struct without its constructor
        var configuration = _Configure(("Headless:Messaging:Nats:Pairs:0:Key", "eu"));

        // when
        var failures = await _StartAsync(_BindShapes, configuration);

        // then
        failures
            .Should()
            .Equal("Headless:Messaging:Nats:Pairs:0 has no option \"Key\" (from in-memory configuration).");
        _ReadShapes(configuration).Should().NotContain("eu");
    }

    [Fact]
    public async Task should_accept_every_key_of_a_section_whose_binder_sets_non_public_properties()
    {
        var failures = await _StartAsync(
            services =>
            {
                _BindNats(services);
                services
                    .AddOptions<ShapeOptions>()
                    .BindSection("Headless:Messaging:Nats", binder => binder.BindNonPublicProperties = true);
            },
            ("Headless:Messaging:Nats:Hidden", "eu")
        );

        failures.Should().BeEmpty();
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
    // Hosts share configuration files, and this one does not register the check.
    [InlineData("Headless:HealthChecks:tenant:eu:Enabled", "false")]
    public async Task should_start_when_a_health_check_key_is_valid(string key, string value)
    {
        var failures = await _StartAsync(_BindNats, (key, value));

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
            .Equal(
                $"Headless:HealthChecks:{check} has no option \"Enbaled\" (from in-memory configuration). Did you mean \"Enabled\"?"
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

    // An application's type shares the section of a Headless one, which is what makes the check read its keys.
    private static void _BindShapes(IServiceCollection services)
    {
        _BindNats(services);
        services.AddOptions<ShapeOptions>().BindSection("Headless:Messaging:Nats");
    }

    private static IEnumerable<string?> _ReadShapes(IConfiguration configuration)
    {
        var options = new ShapeOptions();
        configuration.GetSection("Headless:Messaging:Nats").Bind(options);

        return
        [
            options.Filled.Region,
            options.Constructed?.Region,
            .. options.Items.Select(item => item.Region),
            .. options.Array.Select(item => item.Region),
            options.Unnamed,
            options.DeepRegion,
            options.Computed,
            options.Hidden,
            options.FilledShape.Region,
            .. options.Names,
            .. options.FixedArray,
            .. options.FixedList,
            .. options.FixedMap.Values,
            options.FixedStruct.Region,
            .. options.Pairs.Select(pair => pair.Key),
        ];
    }

    private static IConfigurationRoot _Configure(params (string Key, string Value)[] values)
    {
        var pairs = values.Select(value => KeyValuePair.Create(value.Key, (string?)value.Value));

        return new ConfigurationBuilder().AddInMemoryCollection(pairs).Build();
    }

    private Task<IReadOnlyList<string>> _StartAsync(
        Action<IServiceCollection> register,
        params (string Key, string Value)[] values
    )
    {
        return _StartAsync(register, _Configure(values));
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

    private sealed class ShapeOptions
    {
        public ApplicationOptions Filled { get; } = new();

        public Constructed? Constructed { get; set; }

        public List<Constructed> Items { get; } = [];

        public Constructed[] Array { get; set; } = [];

        [ConfigurationKeyName("")]
        public string? Unnamed { get; set; }

        [ConfigurationKeyName("Deep:Region")]
        public string? DeepRegion { get; set; }

        public string Computed => "computed";

        internal string? Hidden { get; set; }

        public IRegion FilledShape { get; } = new Shape();

        public ICollection<string> Names { get; } = [];

        public string[] FixedArray { get; } = ["fixed"];

        public IReadOnlyList<string> FixedList { get; } = ["fixed"];

        public IReadOnlyDictionary<string, string> FixedMap { get; } =
            new Dictionary<string, string>(StringComparer.Ordinal);

        public RegionStruct FixedStruct { get; }

        public List<KeyValuePair<string, string>> Pairs { get; } = [];
    }

    private interface IRegion
    {
        string? Region { get; set; }
    }

    private sealed class Shape : IRegion
    {
        public string? Region { get; set; }
    }

    private struct RegionStruct
    {
        public string? Region { get; set; }
    }

    private sealed class Constructed(string region)
    {
        internal string Region { get; } = region;
    }

    private sealed class ApplicationOptionsValidator : AbstractValidator<ApplicationOptions>;
}
