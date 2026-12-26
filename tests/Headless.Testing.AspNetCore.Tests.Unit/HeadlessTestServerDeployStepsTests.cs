// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Headless.Testing.AspNetCore;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class HeadlessTestServerDeployStepsTests : TestBase
{
    private HeadlessTestServer<Program>? _server;

    protected override async ValueTask DisposeAsyncCore()
    {
        if (_server is not null)
        {
            await _server.DisposeAsync();
        }

        await base.DisposeAsyncCore();
    }

    [Fact]
    public async Task should_keep_the_provision_and_purge_action_the_application_registered()
    {
        // given — the application's own service registration asks for ProvisionAndPurge, as Program.cs would
        var resource = new CountingProvisioner();
        _server = new HeadlessTestServer<Program>(configureWebHost: builder =>
            builder.ConfigureServices(services =>
            {
                services.AddResourceProvisioner(_ => resource);
                services.AddDeployStepsOnStartup(o => o.Resources = ResourceStartupAction.ProvisionAndPurge);
            })
        );

        // when
        await _server.InitializeAsync();

        // then
        resource.Provisions.Should().Be(1);
        resource
            .Purges.Should()
            .Be(1, "the test server's default must not replace the application's ProvisionAndPurge");
    }

    [Fact]
    public async Task should_fail_the_start_naming_the_deploy_steps_rule_when_the_test_host_runs_on_staging()
    {
        // given
        var resource = new CountingProvisioner();
        _server = new HeadlessTestServer<Program>(
            configureTestServices: services => services.AddResourceProvisioner(_ => resource),
            configureWebHost: builder => builder.UseEnvironment(Microsoft.Extensions.Hosting.Environments.Staging)
        );

        // when
        var initialize = async () => await _server.InitializeAsync();

        // then
        var failure = await initialize.Should().ThrowAsync<DevelopmentOnlyRuleException>();
        failure.Which.RuleIds.Should().Equal(DevelopmentOnlyRules.DeployStepsOnStartup);
        resource.Provisions.Should().Be(0);
    }

    [Fact]
    public async Task should_run_its_deploy_steps_when_the_test_host_runs_as_test()
    {
        // given
        var resource = new CountingProvisioner();
        _server = new HeadlessTestServer<Program>(
            configureTestServices: services => services.AddResourceProvisioner(_ => resource),
            configureWebHost: builder => builder.UseEnvironment(Headless.EnvironmentNames.Test)
        );

        // when
        await _server.InitializeAsync();

        // then
        resource.Provisions.Should().Be(1);
    }

    [Fact]
    public async Task should_start_a_staging_test_host_when_it_runs_no_deploy_steps()
    {
        // given
        var resource = new CountingProvisioner();
        _server = new HeadlessTestServer<Program>(
            configureTestServices: services => services.AddResourceProvisioner(_ => resource),
            configureWebHost: builder => builder.UseEnvironment(Microsoft.Extensions.Hosting.Environments.Staging),
            setupResources: false,
            seed: false
        );

        // when
        await _server.InitializeAsync();

        // then
        resource.Provisions.Should().Be(0);
    }

    [Fact]
    public async Task should_only_provision_resources_by_default()
    {
        // given
        var resource = new CountingProvisioner();
        _server = new HeadlessTestServer<Program>(configureTestServices: services =>
            services.AddResourceProvisioner(_ => resource)
        );

        // when
        await _server.InitializeAsync();

        // then
        resource.Provisions.Should().Be(1);
        resource.Purges.Should().Be(0);
    }

    [Fact]
    public async Task should_start_a_database_free_host_and_derived_variants_without_verifying_resources_or_waiting_for_warmups()
    {
        // given
        var factoryCalls = 0;
        _server = new HeadlessTestServer<Program>(
            configureTestServices: services =>
            {
                services.AddResourceProvisioner(_ =>
                {
                    factoryCalls++;
                    return new FailingVerifyProvisioner("Schema", ResourceStartupCheck.FailStart);
                });
                services.AddResourceProvisioner(_ =>
                {
                    factoryCalls++;
                    return new FailingVerifyProvisioner("RabbitMQ", ResourceStartupCheck.GateReadiness);
                });
                services.AddWarmup(_ => new NeverCompletesWarmup());
            },
            warmupTimeout: TimeSpan.FromMilliseconds(200),
            setupResources: false,
            seed: false,
            verifyResources: false,
            waitForWarmup: false
        );

        // when
        await _server.InitializeAsync().Bounded();
        using var client = _server.CreateClient();
        using var response = await client.GetAsync("/", AbortToken);
        await using var variant = await _server.DeriveAsync().Bounded();

        // then
        response.StatusCode.Should().Be(System.Net.HttpStatusCode.OK);
        factoryCalls.Should().Be(0);
        using var variantClient = variant.CreateClient();
        using var variantResponse = await variantClient.GetAsync("/", AbortToken);
        variantResponse.StatusCode.Should().Be(System.Net.HttpStatusCode.OK);
    }

    [Fact]
    public async Task should_allow_configure_test_services_to_re_enable_a_kind_when_verify_resources_is_false()
    {
        // given
        _server = new HeadlessTestServer<Program>(
            configureTestServices: services =>
            {
                services.AddResourceProvisioner(_ => new FailingVerifyProvisioner(
                    "Schema",
                    ResourceStartupCheck.FailStart
                ));
                services.ConfigureResourceProvisioning(o => o.StartupChecks["Schema"] = ResourceStartupCheck.FailStart);
            },
            setupResources: false,
            seed: false,
            verifyResources: false,
            waitForWarmup: false
        );

        // when
        var act = async () => await _server.InitializeAsync();

        // then
        await act.Should().ThrowAsync<ResourceProvisioningException>().WithMessage("*Schema failing*");
    }

    private sealed class FailingVerifyProvisioner(string kind, ResourceStartupCheck startupCheck) : IResourceProvisioner
    {
        public string Kind => kind;

        public string Name => "failing";

        public ResourceStartupCheck StartupCheck => startupCheck;

        public Task ProvisionAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task VerifyAsync(CancellationToken cancellationToken) =>
            Task.FromException(new InvalidOperationException($"{kind} is missing"));

        public Task PurgeAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task DeleteAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<IReadOnlyList<KeyValuePair<string, string>>> GetStatusAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<KeyValuePair<string, string>>>([]);
    }

    private sealed class NeverCompletesWarmup : IWarmup
    {
        public string Name => "NeverCompletes";

        public Task WarmUpAsync(CancellationToken cancellationToken) => Task.Delay(Timeout.Infinite, cancellationToken);
    }

    private sealed class CountingProvisioner : IResourceProvisioner
    {
        public int Provisions { get; private set; }

        public int Purges { get; private set; }

        public string Kind => "Test";

        public string Name => "counting";

        public Task ProvisionAsync(CancellationToken cancellationToken)
        {
            Provisions++;

            return Task.CompletedTask;
        }

        public Task VerifyAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task PurgeAsync(CancellationToken cancellationToken)
        {
            Purges++;

            return Task.CompletedTask;
        }

        public Task DeleteAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<IReadOnlyList<KeyValuePair<string, string>>> GetStatusAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<KeyValuePair<string, string>>>([]);
    }
}
