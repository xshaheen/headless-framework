// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests.Endpoint;

public sealed class TusEndpointTestHostTests : TestBase
{
    [Fact]
    public async Task should_stop_the_host_before_removing_the_upload_directory()
    {
        // given
        var probe = new StopProbe(failStartup: false);
        var host = await TusEndpointTestHost.StartAsync(_Setup(probe), AbortToken);

        // when
        await host.DisposeAsync();

        // then
        probe.DirectoryExistedAtStop.Should().BeTrue();
        Directory.Exists(host.Directory).Should().BeFalse();
    }

    [Fact]
    public async Task should_stop_the_host_before_removing_the_upload_directory_when_startup_fails()
    {
        // given
        var probe = new StopProbe(failStartup: true);

        // when
        var act = () => TusEndpointTestHost.StartAsync(_Setup(probe), AbortToken);

        // then
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage(StopProbe.StartupFailure);
        probe.DirectoryExistedAtStop.Should().BeTrue();
        Directory.Exists(probe.DirectoryPath).Should().BeFalse();
    }

    [Fact]
    public void should_name_the_remaining_entries_when_the_directory_cannot_be_removed()
    {
        // given
        var directory = Directory.CreateTempSubdirectory("headless-tus-");

        try
        {
            directory.CreateSubdirectory("nested");
            File.WriteAllText(Path.Combine(directory.FullName, "nested", "left-behind"), "");
            var failure = new IOException("Directory not empty.");

            // when
            var act = () => TusEndpointTestHost.DeleteDirectory(directory, _ => throw failure);

            // then
            act.Should()
                .Throw<IOException>()
                .WithMessage($"*{Path.Combine("nested", "left-behind")}*")
                .WithInnerException<IOException>()
                .Which.Should()
                .BeSameAs(failure);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static TusEndpointTestHostSetup _Setup(StopProbe probe)
    {
        return new TusEndpointTestHostSetup
        {
            CreateStore = directory =>
            {
                probe.DirectoryPath = directory;

                return new(directory);
            },
            ConfigureServices = services => services.AddSingleton<IHostedService>(probe),
        };
    }

    /// <summary>Records whether the upload directory was still there when the host stopped its services.</summary>
    private sealed class StopProbe(bool failStartup) : IHostedService
    {
        public const string StartupFailure = "The probe fails the startup.";

        public string? DirectoryPath { get; set; }

        public bool DirectoryExistedAtStop { get; private set; }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            return failStartup ? throw new InvalidOperationException(StartupFailure) : Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            DirectoryExistedAtStop = Directory.Exists(DirectoryPath);

            return Task.CompletedTask;
        }
    }
}
