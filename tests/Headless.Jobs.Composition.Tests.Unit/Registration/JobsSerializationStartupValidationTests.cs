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

    [JsonSerializable(typeof(GeneratedFixture.DiscoveryRequest))]
    private sealed partial class ArgumentsJsonContext : JsonSerializerContext;
}
