// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Blobs;
using Headless.DataProtection;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class DataProtectionKeyRingHealthCheckTests : TestBase
{
    private const string _DefaultContainer = BlobStorageDataProtectionOptions.DefaultContainerName;

    [Fact]
    public async Task should_report_healthy_without_writing_when_existence_style_and_manager_reports_container_exists()
    {
        // given: the default ContainerExistence probe only reads through the container manager.
        var storage = Substitute.For<IBlobStorage>();
        var manager = _CreateManager(exists: true);

        // when
        var result = await _CheckHealthAsync(storage, manager, KeyRingProbeStyle.ContainerExistence);

        // then: healthy via the existence probe — the description names which probe ran, and the cheap
        // manager path never fell through to the sentinel write probe.
        result.Status.Should().Be(HealthStatus.Healthy);
        result
            .Description.Should()
            .Be(DataProtectionKeyRingHealthCheck.ExistenceProbeHealthyDescription(_DefaultContainer));
        storage.ReceivedCalls().Should().BeEmpty("the existence probe must not touch the storage");
    }

    [Fact]
    public async Task should_report_healthy_with_existence_style_even_when_write_access_revoked()
    {
        // given: the container exists but writes are revoked — this pins the DOCUMENTED weaker guarantee of the
        // opt-down: ContainerExistence does not verify write access, so this still reports Healthy.
        var storage = _StubUploadFailure(new NotSupportedException("Simulated lost write access"));
        var manager = _CreateManager(exists: true);

        // when
        var result = await _CheckHealthAsync(storage, manager, KeyRingProbeStyle.ContainerExistence);

        // then
        result.Status.Should().Be(HealthStatus.Healthy);
        result
            .Description.Should()
            .Be(DataProtectionKeyRingHealthCheck.ExistenceProbeHealthyDescription(_DefaultContainer));
    }

    [Fact]
    public async Task should_report_unhealthy_when_existence_style_and_manager_reports_container_missing()
    {
        // given: the container manager answers, but the DataProtection container is gone (deleted after boot —
        // exactly the drift the one-shot startup gate cannot see).
        var storage = Substitute.For<IBlobStorage>();
        var manager = _CreateManager(exists: false);

        // when
        var result = await _CheckHealthAsync(storage, manager, KeyRingProbeStyle.ContainerExistence);

        // then
        result.Status.Should().Be(HealthStatus.Unhealthy);
        result
            .Description.Should()
            .Be(DataProtectionKeyRingHealthCheck.ContainerMissingDescription(_DefaultContainer))
            .And.Contain("resources provision -k DataProtectionKeys");
    }

    [Fact]
    public async Task should_report_unhealthy_with_exception_when_existence_probe_throws()
    {
        // given: the existence probe itself fails (e.g. credentials revoked after boot).
        var backendFailure = new HttpRequestException("Simulated lost credentials");
        var storage = Substitute.For<IBlobStorage>();
        var manager = Substitute.For<IBlobContainerManager>();
        manager
            .ContainerExistsAsync(_DefaultContainer, Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromException<bool>(backendFailure));

        // when
        var result = await _CheckHealthAsync(storage, manager, KeyRingProbeStyle.ContainerExistence);

        // then: the backend exception is surfaced on the result, not thrown out of the check.
        result.Status.Should().Be(HealthStatus.Unhealthy);
        result
            .Description.Should()
            .Be(DataProtectionKeyRingHealthCheck.ExistenceProbeFailedDescription(_DefaultContainer));
        result.Exception.Should().BeSameAs(backendFailure);
    }

    [Fact]
    public async Task should_report_unhealthy_with_exception_when_existence_probe_hits_backend_timeout()
    {
        // given: the storage SDK times out internally (TaskCanceledException) while the caller's token is still live.
        var backendTimeout = new TaskCanceledException("Simulated backend timeout");
        var storage = Substitute.For<IBlobStorage>();
        var manager = Substitute.For<IBlobContainerManager>();
        manager
            .ContainerExistsAsync(_DefaultContainer, Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromException<bool>(backendTimeout));

        // when
        var result = await _CheckHealthAsync(storage, manager, KeyRingProbeStyle.ContainerExistence);

        // then: reported with the probe description and exception, not treated as caller cancellation.
        result.Status.Should().Be(HealthStatus.Unhealthy);
        result
            .Description.Should()
            .Be(DataProtectionKeyRingHealthCheck.ExistenceProbeFailedDescription(_DefaultContainer));
        result.Exception.Should().BeSameAs(backendTimeout);
    }

    [Fact]
    public async Task should_propagate_caller_cancellation_from_existence_probe()
    {
        var storage = Substitute.For<IBlobStorage>();
        var manager = Substitute.For<IBlobContainerManager>();
        manager
            .ContainerExistsAsync(_DefaultContainer, Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                call.Arg<CancellationToken>().ThrowIfCancellationRequested();
                return ValueTask.FromResult(true);
            });
        var (check, context) = _CreateHealthCheck(storage, manager, KeyRingProbeStyle.ContainerExistence);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var act = async () => await check.CheckHealthAsync(context, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task should_report_healthy_by_listing_keys_without_writing_when_no_manager_wired()
    {
        // given: pre-provisioned wiring has no existence API, so the read-only probe lists the key blobs instead.
        var storage = _StorageListing("key-1.xml");

        // when
        var result = await _CheckHealthAsync(storage, manager: null);

        // then
        result.Status.Should().Be(HealthStatus.Healthy);
        result
            .Description.Should()
            .Be(DataProtectionKeyRingHealthCheck.KeyListingHealthyDescription(_DefaultContainer));
        _AssertNothingWritten(storage);
    }

    [Fact]
    public async Task should_report_failure_status_naming_resources_provision_when_no_key_is_listed()
    {
        // given: the probe's own sentinel is not a key, so a ring holding only it is still empty.
        var storage = _StorageListing(BlobStorageDataProtectionXmlRepository.WriteProbeBlobName);

        // when
        var result = await _CheckHealthAsync(storage, manager: null);

        // then
        result.Status.Should().Be(HealthStatus.Unhealthy);
        result
            .Description.Should()
            .Be(DataProtectionKeyRingHealthCheck.KeyListingEmptyDescription(_DefaultContainer))
            .And.Contain("resources provision");
        _AssertNothingWritten(storage);
    }

    [Fact]
    public async Task should_report_unhealthy_with_exception_when_the_key_listing_fails()
    {
        // given
        var storage = Substitute.For<IBlobStorage>();
        var failure = new IOException("Simulated read failure");
        storage.ListAsync(default!, AbortToken).ReturnsForAnyArgs(_ => ValueTask.FromException<BlobPage>(failure));

        // when
        var result = await _CheckHealthAsync(storage, manager: null);

        // then
        result.Status.Should().Be(HealthStatus.Unhealthy);
        result.Description.Should().Be(DataProtectionKeyRingHealthCheck.KeyListingFailedDescription(_DefaultContainer));
        result.Exception.Should().NotBeNull();
    }

    [Fact]
    public async Task should_report_healthy_via_write_probe_when_write_probe_style_opted_in()
    {
        // given: the opt-in write probe on pre-provisioned wiring (no manager). The bare substitute accepts uploads
        // and deletes.
        var storage = Substitute.For<IBlobStorage>();

        // when
        var result = await _CheckHealthAsync(storage, manager: null, KeyRingProbeStyle.WriteProbe);

        // then: healthy via the write probe (distinct description from the existence probe), and the sentinel
        // was uploaded AND deleted so it does not accumulate.
        result.Status.Should().Be(HealthStatus.Healthy);
        result
            .Description.Should()
            .Be(DataProtectionKeyRingHealthCheck.WriteProbeHealthyDescription(_DefaultContainer));
        await _AssertSentinelUploadedAndDeletedAsync(storage);
    }

    [Fact]
    public async Task should_report_unhealthy_with_exception_when_write_probe_fails()
    {
        // given: no manager and lost write access — the sentinel upload fails terminally.
        var storage = _StubUploadFailure(new NotSupportedException("Simulated lost write access"));

        // when
        var result = await _CheckHealthAsync(storage, manager: null, KeyRingProbeStyle.WriteProbe);

        // then: the probe's contextual wrap (naming the container and remediation) is surfaced on the result.
        result.Status.Should().Be(HealthStatus.Unhealthy);
        result.Description.Should().Be(DataProtectionKeyRingHealthCheck.WriteProbeFailedDescription(_DefaultContainer));
        result
            .Exception.Should()
            .BeOfType<InvalidOperationException>()
            .Which.InnerException.Should()
            .BeOfType<NotSupportedException>();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_report_degraded_when_xml_repository_is_missing_or_not_blob_backed(
        bool hasNonBlobRepository
    )
    {
        // given: registration misuse (persisting elsewhere or unconfigured), not an outage.
        var options = new KeyManagementOptions
        {
            XmlRepository = hasNonBlobRepository ? Substitute.For<IXmlRepository>() : null,
        };
        var check = new DataProtectionKeyRingHealthCheck(Options.Create(options), KeyRingProbeStyle.WriteProbe);

        // when
        var result = await check.CheckHealthAsync(_CreateContext(check), AbortToken);

        // then
        result.Status.Should().Be(HealthStatus.Degraded);
        result.Description.Should().Contain("not persisting to blob storage");

        if (!hasNonBlobRepository)
        {
            result.Description.Should().Contain("<none>");
        }
    }

    [Fact]
    public void should_register_check_with_default_name_and_empty_tags()
    {
        // given
        var services = new ServiceCollection();

        // when
        services.AddHealthChecks().AddDataProtectionKeyRing();

        // then: the registration carries the defaults and its factory DI-activates our check (a missing
        // data-protection setup must not break resolution — IOptions falls back to an empty instance).
        using var provider = services.BuildServiceProvider();
        var registration = _GetSingleRegistration(provider);
        registration.Name.Should().Be(DataProtectionHealthChecksExtensions.DefaultName);
        registration.FailureStatus.Should().Be(HealthStatus.Unhealthy);
        registration.Tags.Should().BeEmpty();
        registration.Factory(provider).Should().BeOfType<DataProtectionKeyRingHealthCheck>();
    }

    [Fact]
    public void should_register_check_with_custom_name_failure_status_tags_and_probe_style()
    {
        // given
        var services = new ServiceCollection();

        // when
        services
            .AddHealthChecks()
            .AddDataProtectionKeyRing(
                name: "keys",
                failureStatus: HealthStatus.Degraded,
                tags: ["ready"],
                probeStyle: KeyRingProbeStyle.WriteProbe
            );

        // then
        using var provider = services.BuildServiceProvider();
        var registration = _GetSingleRegistration(provider);
        registration.Name.Should().Be("keys");
        registration.FailureStatus.Should().Be(HealthStatus.Degraded);
        registration.Tags.Should().BeEquivalentTo(["ready"]);
    }

    [Fact]
    public async Task should_flow_probe_style_through_registration_factory()
    {
        // given: a WriteProbe registration resolved through DI — the style must reach the activated check, not just
        // the registration metadata.
        var services = new ServiceCollection();
        var storage = Substitute.For<IBlobStorage>();
        var manager = Substitute.For<IBlobContainerManager>();
        services.AddDataProtection().PersistKeysToBlobStorage(storage, manager);
        services.AddHealthChecks().AddDataProtectionKeyRing(probeStyle: KeyRingProbeStyle.WriteProbe);

        await using var provider = services.BuildServiceProvider();
        var registration = provider
            .GetRequiredService<IOptions<HealthCheckServiceOptions>>()
            .Value.Registrations.Should()
            .ContainSingle(r =>
                string.Equals(r.Name, DataProtectionHealthChecksExtensions.DefaultName, StringComparison.Ordinal)
            )
            .Which;
        var check = registration.Factory(provider);

        // when
        var result = await check.CheckHealthAsync(new HealthCheckContext { Registration = registration }, AbortToken);

        // then: the write probe ran (not the default existence probe).
        result
            .Description.Should()
            .Be(DataProtectionKeyRingHealthCheck.WriteProbeHealthyDescription(_DefaultContainer));
        await _AssertSentinelUploadedAndDeletedAsync(storage);
        await manager.DidNotReceiveWithAnyArgs().ContainerExistsAsync(default!, AbortToken);
    }

    [Fact]
    public async Task should_resolve_from_di_and_report_through_health_check_service()
    {
        // given: a full DI composition — data protection persisting to a managed blob store.
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.AddProvider(LoggerProvider));
        var storage = Substitute.For<IBlobStorage>();
        var manager = _CreateManager(exists: true);
        services.AddDataProtection().PersistKeysToBlobStorage(storage, manager);
        services.AddHealthChecks().AddDataProtectionKeyRing();

        await using var provider = services.BuildServiceProvider();

        // when: the real HealthCheckService runs the registered checks.
        var report = await provider.GetRequiredService<HealthCheckService>().CheckHealthAsync(AbortToken);

        // then
        var entry = report.Entries.Should().ContainKey(DataProtectionHealthChecksExtensions.DefaultName).WhoseValue;
        entry.Status.Should().Be(HealthStatus.Healthy);
        entry
            .Description.Should()
            .Be(DataProtectionKeyRingHealthCheck.ExistenceProbeHealthyDescription(_DefaultContainer));
    }

    #region Helper Methods

    private static IBlobContainerManager _CreateManager(bool exists)
    {
        var manager = Substitute.For<IBlobContainerManager>();
        manager
            .ContainerExistsAsync(_DefaultContainer, Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(exists));

        return manager;
    }

    private static IBlobStorage _StubUploadFailure(Exception exception)
    {
        var storage = Substitute.For<IBlobStorage>();
        storage.UploadAsync(default!, default!, null, null, AbortToken).ReturnsForAnyArgs(_ => throw exception);

        return storage;
    }

    /// <summary>Builds and invokes the health check against a repository wired directly with the given storage/manager pair.</summary>
    private static Task<HealthCheckResult> _CheckHealthAsync(
        IBlobStorage storage,
        IBlobContainerManager? manager,
        KeyRingProbeStyle probeStyle = KeyRingProbeStyle.ContainerExistence
    )
    {
        var (check, context) = _CreateHealthCheck(storage, manager, probeStyle);

        return check.CheckHealthAsync(context, AbortToken);
    }

    private static (DataProtectionKeyRingHealthCheck Check, HealthCheckContext Context) _CreateHealthCheck(
        IBlobStorage storage,
        IBlobContainerManager? manager,
        KeyRingProbeStyle probeStyle = KeyRingProbeStyle.ContainerExistence
    )
    {
        var repository = new BlobStorageDataProtectionXmlRepository(storage, manager);
        var check = new DataProtectionKeyRingHealthCheck(
            Options.Create(new KeyManagementOptions { XmlRepository = repository }),
            probeStyle
        );

        return (check, _CreateContext(check));
    }

    private static HealthCheckContext _CreateContext(IHealthCheck check)
    {
        return new HealthCheckContext
        {
            Registration = new HealthCheckRegistration(
                DataProtectionHealthChecksExtensions.DefaultName,
                check,
                failureStatus: null,
                tags: null
            ),
        };
    }

    private static HealthCheckRegistration _GetSingleRegistration(ServiceProvider provider)
    {
        return provider
            .GetRequiredService<IOptions<HealthCheckServiceOptions>>()
            .Value.Registrations.Should()
            .ContainSingle()
            .Which;
    }

    /// <summary>A storage substitute whose container listing returns the given blob names.</summary>
    private static IBlobStorage _StorageListing(params string[] names)
    {
        var storage = Substitute.For<IBlobStorage>();
        storage
            .ListAsync(default!, AbortToken)
            .ReturnsForAnyArgs(_ =>
                ValueTask.FromResult(
                    new BlobPage(
                        names
                            .Select(name => new BlobInfo
                            {
                                BlobKey = name,
                                Created = DateTimeOffset.UnixEpoch,
                                Modified = DateTimeOffset.UnixEpoch,
                                Size = 1,
                            })
                            .ToList(),
                        null
                    )
                )
            );

        return storage;
    }

    private static void _AssertNothingWritten(IBlobStorage storage)
    {
        storage
            .ReceivedCalls()
            .Select(call => call.GetMethodInfo().Name)
            .Should()
            .NotContain([nameof(IBlobStorage.UploadAsync), nameof(IBlobStorage.DeleteAsync)]);
    }

    private static async Task _AssertSentinelUploadedAndDeletedAsync(IBlobStorage storage)
    {
        await storage
            .Received(1)
            .UploadAsync(
                Arg.Is<BlobLocation>(l => l.Path == BlobStorageDataProtectionXmlRepository.WriteProbeBlobName),
                Arg.Any<Stream>(),
                Arg.Any<string?>(),
                Arg.Any<IReadOnlyDictionary<string, string>?>(),
                Arg.Any<CancellationToken>()
            );
        await storage
            .Received(1)
            .DeleteAsync(
                Arg.Is<BlobLocation>(l => l.Path == BlobStorageDataProtectionXmlRepository.WriteProbeBlobName),
                Arg.Any<CancellationToken>()
            );
    }

    #endregion
}
