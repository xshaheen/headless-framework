// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using GeneratedFixture = Headless.Jobs.GeneratedDiscoveryFixture;

namespace Tests.Registration;

/// <summary>
/// A host does not start when a registered job's argument type has no JSON metadata, whatever else it has turned off.
/// </summary>
public sealed partial class JobsSerializationStartupValidationTests : TestBase
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_fail_host_start_naming_the_argument_type_without_metadata(bool disableInitialization)
    {
        // given
        using var host = _CreateHost(
            json => json.TypeInfoResolver = JsonTypeInfoResolver.Combine(),
            disableInitialization
        );

        // when
        var start = () => host.StartAsync(AbortToken);

        // then
        var error = (await start.Should().ThrowExactlyAsync<InvalidOperationException>()).Which;
        error
            .Message.Should()
            .ContainAll(
                typeof(GeneratedFixture.DiscoveryRequest).FullName!,
                GeneratedFixture.DiscoveryJobs.FunctionName,
                "ConfigureRequestJsonOptions",
                "JsonSerializerContext"
            )
            .And.NotContain(GeneratedFixture.DiscoveryCloseDay.FunctionName);
    }

    [Fact]
    public async Task should_report_the_missing_metadata_with_the_other_failed_startup_checks()
    {
        // given
        using var host = _CreateHost(
            json => json.TypeInfoResolver = JsonTypeInfoResolver.Combine(),
            disableInitialization: true,
            services => services.AddStartupValidator(_ => new FailingValidator())
        );

        // when
        var start = () => host.StartAsync(AbortToken);

        // then
        var error = (await start.Should().ThrowExactlyAsync<StartupValidationException>()).Which;
        error.InnerExceptions.Should().HaveCount(2);
        error.Message.Should().ContainAll(typeof(GeneratedFixture.DiscoveryRequest).FullName!, FailingValidator.Reason);
    }

    [Fact]
    public async Task should_start_when_a_serializer_context_declares_every_argument_type()
    {
        // given
        using var host = _CreateHost(
            json => json.TypeInfoResolver = ArgumentsJsonContext.Default,
            disableInitialization: true
        );

        // when
        var start = () => host.StartAsync(AbortToken);

        // then
        await start.Should().NotThrowAsync();
        await host.StopAsync(AbortToken);
    }

    [Fact]
    public async Task should_start_when_custom_options_name_no_resolver_and_reflection_is_enabled()
    {
        // given
        using var host = _CreateHost(
            json => json.PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            disableInitialization: true
        );

        // when
        await host.StartAsync(AbortToken);

        // then
        var options = host.Services.GetRequiredService<JobsRequestSerializationOptions>().SerializerOptions;
        options.IsReadOnly.Should().BeTrue();
        options.TryGetTypeInfo(typeof(GeneratedFixture.DiscoveryRequest), out _).Should().BeTrue();
        await host.StopAsync(AbortToken);
    }

    [Fact]
    public async Task should_report_a_type_with_an_invalid_contract_and_still_check_the_types_after_it()
    {
        // given
        var builder = Host.CreateEmptyApplicationBuilder(
            new HostApplicationBuilderSettings { EnvironmentName = Environments.Development }
        );
        builder.Services.AddLogging();
        builder.Services.AddHeadlessJobs(jobs =>
        {
            jobs.DisableBackgroundServices();
            jobs.DisableStartupInitialization();
            jobs.ConfigureRequestJsonOptions(json => json.TypeInfoResolver = new ResolverWithoutMissingArgs());
            jobs.AddModule<UnusableArgumentsModule>();
        });
        using var host = builder.Build();

        // when
        var start = () => host.StartAsync(AbortToken);

        // then
        var error = (await start.Should().ThrowExactlyAsync<InvalidOperationException>()).Which;
        error
            .Message.Should()
            .ContainAll(
                typeof(CollidingArgs).ToString(),
                UnusableArgumentsModule.CollidingJob,
                typeof(MissingArgs).ToString(),
                UnusableArgumentsModule.MissingJob
            );
    }

    [Fact]
    public async Task should_check_a_job_declared_with_a_descriptor_and_no_request_type()
    {
        // given
        var builder = Host.CreateEmptyApplicationBuilder(
            new HostApplicationBuilderSettings { EnvironmentName = Environments.Development }
        );
        builder.Services.AddLogging();
        builder.Services.AddHeadlessJobs(jobs =>
        {
            jobs.DisableBackgroundServices();
            jobs.DisableStartupInitialization();
            jobs.ConfigureRequestJsonOptions(json => json.TypeInfoResolver = JsonTypeInfoResolver.Combine());
            jobs.AddModule<DescriptorOnlyModule>();
        });
        using var host = builder.Build();

        // when
        var start = () => host.StartAsync(AbortToken);

        // then
        var error = (await start.Should().ThrowExactlyAsync<InvalidOperationException>()).Which;
        error.Message.Should().ContainAll(typeof(MissingArgs).ToString(), DescriptorOnlyModule.UndoJob);
    }

    [Fact]
    public async Task should_leave_a_catalog_that_cannot_be_built_to_the_check_that_owns_it()
    {
        // given
        var builder = Host.CreateEmptyApplicationBuilder(
            new HostApplicationBuilderSettings { EnvironmentName = Environments.Development }
        );
        builder.Services.AddLogging();
        builder.Services.AddHeadlessJobs(jobs =>
        {
            jobs.DisableBackgroundServices();
            jobs.DisableStartupInitialization();
            jobs.AddModule<ConflictingCatalogModule>();
        });
        using var host = builder.Build();

        // when
        var start = () => host.StartAsync(AbortToken);

        // then
        await start.Should().ThrowExactlyAsync<InvalidOperationException>().WithMessage("*mapped more than once*");
    }

    private static IHost _CreateHost(
        Action<JsonSerializerOptions> configureJson,
        bool disableInitialization,
        Action<IServiceCollection>? configureServices = null
    )
    {
        var builder = Host.CreateEmptyApplicationBuilder(
            new HostApplicationBuilderSettings { EnvironmentName = Environments.Development }
        );
        builder.Services.AddLogging();
        builder.Services.AddSingleton<GeneratedFixture.DiscoveryProbe>();
        builder.Services.AddModule<GeneratedFixture.DiscoveryModule>();
        builder.Services.AddHeadlessJobs(jobs =>
        {
            jobs.DisableBackgroundServices();
            jobs.ConfigureRequestJsonOptions(configureJson);

            if (disableInitialization)
            {
                jobs.DisableStartupInitialization();
            }
        });
        configureServices?.Invoke(builder.Services);

        return builder.Build();
    }

    private sealed class FailingValidator : IHeadlessStartupValidator
    {
        public const string Reason = "another check failed";

        public Task ValidateAsync(CancellationToken cancellationToken) => throw new InvalidOperationException(Reason);
    }

    private sealed record CollidingArgs
    {
        [JsonPropertyName("value")]
        public string? First { get; init; }

        [JsonPropertyName("value")]
        public string? Second { get; init; }
    }

    private sealed record MissingArgs(string Value);

    private sealed class ResolverWithoutMissingArgs : IJsonTypeInfoResolver
    {
        private readonly DefaultJsonTypeInfoResolver _reflection = new();

        public JsonTypeInfo? GetTypeInfo(Type type, JsonSerializerOptions options) =>
            type == typeof(MissingArgs) ? null : _reflection.GetTypeInfo(type, options);
    }

    private sealed class UnusableArgumentsModule : IJobsModule
    {
        // Ordered so the invalid contract is checked first.
        public const string CollidingJob = "tests.arguments.a-colliding";
        public const string MissingJob = "tests.arguments.b-missing";

        private UnusableArgumentsModule() { }

        static void IJobsModule.Register(JobsCatalogBuilder catalog)
        {
            TestJobs.Add(catalog, CollidingJob, typeof(CollidingArgs), typeof(CollidingArgs));
            TestJobs.Add(catalog, MissingJob, typeof(MissingArgs), typeof(MissingArgs));
        }
    }

    private sealed class DescriptorOnlyModule : IJobsModule
    {
        public const string UndoJob = "tests.arguments.undo";

        private DescriptorOnlyModule() { }

        static void IJobsModule.Register(JobsCatalogBuilder catalog)
        {
            catalog.AddDescriptors(
                new Dictionary<string, JobFunctionDescriptor>(StringComparer.Ordinal)
                {
                    [UndoJob] = new(UndoJob, typeof(MissingArgs), string.Empty, JobPriority.Normal, 0),
                }
            );
        }
    }

    private sealed class ConflictingCatalogModule : IJobsModule
    {
        private ConflictingCatalogModule() { }

        static void IJobsModule.Register(JobsCatalogBuilder catalog)
        {
            // Two jobs under one job type is a catalog the registry refuses to build.
            TestJobs.Add(catalog, "tests.conflict.first", typeof(ConflictingCatalogModule));
            TestJobs.Add(catalog, "tests.conflict.second", typeof(ConflictingCatalogModule));
        }
    }

    [JsonSerializable(typeof(GeneratedFixture.DiscoveryRequest))]
    private sealed partial class ArgumentsJsonContext : JsonSerializerContext;
}
