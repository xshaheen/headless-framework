// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Messaging;
using Headless.Notifications;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests;

/// <summary>
/// Each delivery starts in a host that sets up only what that delivery needs. A host that delivers through Jobs has no
/// messaging, so a consumer the package registered anyway would stop its start.
/// </summary>
public sealed class NotificationDeliveryHostTests : TestBase
{
    // The third one is the runtime's own: the ledger can delete old rows, and Jobs runs that for every such package.
    private static readonly string[] _Jobs =
    [
        "headless.notifications.dispatch",
        "headless.notifications.sweep",
        JobsRetentionOptions.RetentionJobName,
    ];

    [Fact]
    public async Task should_start_with_jobs_alone_when_jobs_deliver()
    {
        // given
        using var host = _Build(static services =>
        {
            services.AddHeadlessJobs();
            services.AddHeadlessNotifications(static setup => setup.UseInMemory().UseJobsDelivery());
        });

        // when
        await host.StartAsync(AbortToken);

        // then
        var (jobs, consumers) = await _RegisteredAsync(host);
        jobs.Should().BeEquivalentTo(_Jobs);
        consumers.Should().BeNull("the host has no messaging");
        await host.StopAsync(AbortToken);
    }

    [Fact]
    public async Task should_start_with_messaging_and_jobs_when_messaging_delivers()
    {
        // given the jobs too, because the sweep runs through them under either delivery
        using var host = _Build(static services =>
        {
            services.AddHeadlessJobs();
            services.AddHeadlessMessaging(static messaging =>
            {
                messaging.UseInMemory();
                messaging.UseInMemoryStorage();
                messaging.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
            });
            services.AddHeadlessNotifications(static setup => setup.UseInMemory().UseMessagingDelivery());
        });

        // when
        await host.StartAsync(AbortToken);
        // The host does not wait for messaging, so a failure there shows only here.
        await host.Services.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        // then
        var (jobs, consumers) = await _RegisteredAsync(host);
        jobs.Should().BeEquivalentTo(_Jobs);
        consumers.Should().BeEquivalentTo("headless.notifications.dispatch");
        await host.StopAsync(AbortToken);
    }

    private static IHost _Build(Action<IServiceCollection> configure)
    {
        var builder = Host.CreateEmptyApplicationBuilder(
            new HostApplicationBuilderSettings { EnvironmentName = Headless.EnvironmentNames.Test }
        );
        configure(builder.Services);

        return builder.Build();
    }

    /// <summary>What the host registered, from its manifest. A feature the host never set up has no section.</summary>
    private async Task<(string[]? Jobs, string[]? Consumers)> _RegisteredAsync(IHost host)
    {
        using var stream = new MemoryStream();
        await HostManifest.WriteAsync(host.Services, stream, AbortToken);
        using var manifest = JsonDocument.Parse(stream.ToArray());
        var sections = manifest.RootElement.GetProperty("sections");

        return (Read("jobs", "functions", "name"), Read("messaging", "consumers", "identity"));

        string[]? Read(string section, string list, string property) =>
            sections.TryGetProperty(section, out var value)
                ? [.. value.GetProperty(list).EnumerateArray().Select(item => item.GetProperty(property).GetString()!)]
                : null;
    }
}
