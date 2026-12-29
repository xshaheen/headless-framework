// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Headless.Messaging;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Fixture = Headless.Messaging.GeneratedModuleFixture;

namespace Tests.Registration;

/// <summary>
/// A host that adds a module with consumers and never calls <c>AddHeadlessMessaging</c> would receive nothing without a
/// word, so neither its start nor a command that provisions its resources gets past the options validation.
/// </summary>
public sealed class MessagingSetupCheckTests : TestBase
{
    [Fact]
    public async Task should_fail_the_start_naming_each_module_and_the_call_before_any_hosted_service_runs()
    {
        // given
        var provisioning = Substitute.For<IHostedLifecycleService>();
        using var host = _BuildHost(services =>
        {
            services.AddSingleton<IHostedService>(provisioning);
            services.AddModule<Fixture.FixtureModule>();
            GeneratedConsumers.Record<QueueBatchModule>(services);
        });

        // when
        var act = () => host.StartAsync(AbortToken);

        // then
        var failures = (await act.Should().ThrowAsync<OptionsValidationException>()).Which.Failures;
        failures
            .Should()
            .ContainSingle("one missing call is one failure, however many modules need it")
            .Which.Should()
            .Contain(typeof(Fixture.FixtureModule).FullName)
            .And.Contain(typeof(QueueBatchModule).FullName)
            .And.Contain("services.AddHeadlessMessaging(...)");
        await provisioning.DidNotReceiveWithAnyArgs().StartingAsync(AbortToken);
    }

    [Fact]
    public void should_not_ask_for_the_probe_of_a_container_that_has_none()
    {
        // given - a container that cannot tell which services it holds is not one that skipped the setup
        var check = new MessagingSetupCheck(Substitute.For<IServiceProvider>());

        // when
        var result = check.Validate(Options.DefaultName, new MessagingSetupRequirement());

        // then
        result.Succeeded.Should().BeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_start_and_register_the_consumers_when_the_module_is_added_before_or_after_messaging(
        bool moduleFirst
    )
    {
        // given
        using var host = _BuildHost(services =>
        {
            if (moduleFirst)
            {
                services.AddModule<Fixture.FixtureModule>();
                _AddMessaging(services);
            }
            else
            {
                _AddMessaging(services);
                services.AddModule<Fixture.FixtureModule>();
            }
        });

        // when
        await host.StartAsync(AbortToken);
        await host.Services.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        // then
        _Identities(host).Should().BeEquivalentTo(_FixtureIdentities);
        await host.StopAsync(AbortToken);
    }

    [Fact]
    public async Task should_register_the_consumers_once_when_the_module_is_added_twice()
    {
        // given
        using var host = _BuildHost(static services =>
        {
            services.AddModule<Fixture.FixtureModule>();
            services.AddModule<Fixture.FixtureModule>();
            services.ConfigureMessaging(messaging => messaging.AddModule<Fixture.FixtureModule>());
            _AddMessaging(services);
        });

        // when
        await host.StartAsync(AbortToken);
        await host.Services.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        // then
        _Identities(host).Should().BeEquivalentTo(_FixtureIdentities);
        await host.StopAsync(AbortToken);
    }

    [Theory]
    [InlineData("deploy")]
    [InlineData("check")]
    [InlineData("describe")]
    public async Task should_fail_a_host_command_when_the_host_has_no_messaging(string command)
    {
        // given
        var host = _BuildHost(static services => services.AddModule<Fixture.FixtureModule>());

        // when
        var exitCode = await host.RunHeadlessAsync([command], AbortToken);

        // then
        exitCode.Should().Be(HostCommandExitCodes.Failure);
    }

    [Fact]
    public async Task should_start_without_messaging_when_the_consumers_are_optional()
    {
        // given - ConfigureMessaging records the consumers for a host that may have no messaging
        using var host = _BuildHost(static services =>
            services.ConfigureMessaging(static messaging => messaging.AddModule<Fixture.FixtureModule>())
        );

        // when
        var act = () => host.StartAsync(AbortToken);

        // then
        await act.Should().NotThrowAsync();
        await host.StopAsync(AbortToken);
    }

    private static readonly string[] _FixtureIdentities =
    [
        Fixture.InvoiceProjection.Identity,
        Fixture.IssueInvoice.Identity,
        Fixture.LedgerProjection.Identity,
        Fixture.LedgerProjection.Identity,
        Fixture.OrderProjection.Identity,
    ];

    private static void _AddMessaging(IServiceCollection services) =>
        services.AddHeadlessMessaging(static setup =>
        {
            setup.UseInMemory();
            setup.UseProcessLocalInMemoryStorage();
        });

    private static IEnumerable<string> _Identities(IHost host) =>
        host.Services.GetRequiredService<IConsumerRegistry>().GetAll().Select(x => x.ConsumerIdentity);

    private static IHost _BuildHost(Action<IServiceCollection> configure) =>
        new HostBuilder()
            .UseEnvironment(Headless.EnvironmentNames.Test)
            .ConfigureServices(services =>
            {
                // Keeps the test from installing the process-wide Ctrl+C / ProcessExit handlers ConsoleLifetime adds.
                services.AddSingleton<IHostLifetime, NoopHostLifetime>();
                services.AddSingleton<Fixture.FixtureProbe>();
                configure(services);
            })
            .Build();

    private sealed class NoopHostLifetime : IHostLifetime
    {
        public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
