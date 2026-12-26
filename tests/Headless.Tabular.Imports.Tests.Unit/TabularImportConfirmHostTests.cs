// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Blobs;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Messaging;
using Headless.Tabular;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests;

/// <summary>
/// Each way to confirm an import starts in a host that sets up only that way. What the package registered for the other
/// way would stop the start, because its setup is missing.
/// </summary>
public sealed class TabularImportConfirmHostTests : TestBase
{
    [Fact]
    public async Task should_start_with_jobs_alone_when_jobs_confirm()
    {
        // given
        using var host = _Build(static services =>
        {
            services.AddHeadlessJobs();
            services.AddHeadlessTabularImports(static tabular => tabular.UseInMemory().UseJobsConfirm());
        });

        // when
        await host.StartAsync(AbortToken);

        // then
        var (jobs, consumers) = await _RegisteredAsync(host);
        // The third one is the runtime's own: imports can delete old runs, and Jobs runs that for every such package.
        jobs.Should()
            .BeEquivalentTo("tabular.import-confirm", "tabular.import-sweep", JobsRetentionOptions.RetentionJobName);
        consumers.Should().BeNull("the host has no messaging");
        await host.StopAsync(AbortToken);
    }

    [Fact]
    public async Task should_start_with_messaging_alone_when_the_outbox_confirms()
    {
        // given
        using var host = _Build(static services =>
        {
            services.AddHeadlessMessaging(static messaging =>
            {
                messaging.UseInMemory();
                messaging.UseInMemoryStorage();
                messaging.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
            });
            services.AddHeadlessTabularImports(static tabular => tabular.UseInMemory().UseOutboxConfirm());
        });

        // when
        await host.StartAsync(AbortToken);
        // The host does not wait for messaging, so a failure there shows only here.
        await host.Services.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        // then
        var (jobs, consumers) = await _RegisteredAsync(host);
        jobs.Should().BeNull("the host has no jobs");
        consumers.Should().BeEquivalentTo("tabular.import-confirm");
        host.Services.GetRequiredService<IConsumerRegistry>()
            .GetAll()
            .Should()
            .ContainSingle()
            .Which.MessageName.Should()
            .Be("tabular.import-confirm", "imports queued by an earlier release wait under this name");
        await host.StopAsync(AbortToken);
    }

    private static IHost _Build(Action<IServiceCollection> configure)
    {
        var builder = Host.CreateEmptyApplicationBuilder(
            new HostApplicationBuilderSettings { EnvironmentName = Headless.EnvironmentNames.Test }
        );
        // The package stages files in whatever blob storage the application chose.
        builder.Services.AddSingleton<IBlobStorage>(new InMemoryTestBlobStorage());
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
