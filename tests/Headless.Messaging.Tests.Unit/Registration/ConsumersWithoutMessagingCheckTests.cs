// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Headless.Messaging;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Fixture = Headless.Messaging.GeneratedModuleFixture;

namespace Tests.Registration;

/// <summary>
/// A host that adds a module with consumers and never calls <c>AddHeadlessMessaging</c> would drop every message without
/// a word, so it does not start; a command that provisions and exits still runs.
/// </summary>
public sealed class ConsumersWithoutMessagingCheckTests : TestBase
{
    [Fact]
    public async Task should_fail_the_start_and_name_the_call_when_the_host_has_no_messaging()
    {
        // given
        using var host = _BuildHost(static services => services.AddModule<Fixture.AppModule>());

        // when
        var act = () => host.StartAsync(AbortToken);

        // then
        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage(
            $"*{typeof(Fixture.AppModule).FullName}*services.AddHeadlessMessaging(...)*"
        );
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
                services.AddModule<Fixture.AppModule>();
                _AddMessaging(services);
            }
            else
            {
                _AddMessaging(services);
                services.AddModule<Fixture.AppModule>();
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
            services.AddModule<Fixture.AppModule>();
            services.AddModule<Fixture.AppModule>();
            services.ConfigureMessaging(messaging => messaging.AddModule<Fixture.AppModule>());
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
    public async Task should_run_a_host_command_when_the_host_has_no_messaging(string command)
    {
        // given
        var host = _BuildHost(static services => services.AddModule<Fixture.AppModule>());

        // when
        var exitCode = await host.RunHeadlessAsync([command], AbortToken);

        // then
        exitCode.Should().Be(HostCommandExitCodes.Success);
    }

    [Fact]
    public async Task should_start_without_messaging_when_the_consumers_are_optional()
    {
        // given - ConfigureMessaging records the consumers for a host that may have no messaging
        using var host = _BuildHost(static services =>
            services.ConfigureMessaging(static messaging => messaging.AddModule<Fixture.AppModule>())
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
