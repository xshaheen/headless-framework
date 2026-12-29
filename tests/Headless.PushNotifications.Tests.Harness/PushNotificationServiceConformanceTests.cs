// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.PushNotifications;
using Headless.Testing.Tests;

namespace Tests;

/// <summary>
/// Cross-provider conformance contract that every real <see cref="IPushNotificationService"/> implementation must
/// satisfy.
/// </summary>
/// <remarks>
/// <para>
/// Concrete provider test classes derive from this, wire the provider's backend double through
/// <see cref="CreateAcceptingService"/> and <see cref="CreateServiceReportingUnregistered"/>, and re-expose each
/// scenario as an xUnit <c>[Fact]</c> override (<c>[Fact] public override Task should_…() =&gt; base.should_…();</c>).
/// Only the portable contract belongs here: input validation before any backend call, per-device outcomes in input
/// order, unregistered-identifier reporting, and cancellation. Provider limits, payload mapping, batching, retries,
/// and transport-fault handling stay in provider-specific test classes, because the interface leaves whole-call
/// transport failure implementation-specific.
/// </para>
/// <para>
/// Both seams must return a backend double that honors the <see cref="CancellationToken"/> it receives and throws
/// <see cref="OperationCanceledException"/> when that token is already cancelled. A service that only forwards the
/// token without inspecting it passes the cancellation scenario only through that double, the same way the real
/// backend client would cancel.
/// </para>
/// <para>
/// The no-op development provider does not belong here: it never validates input and never fails, by design.
/// </para>
/// </remarks>
public abstract class PushNotificationServiceConformanceTests : TestBase
{
    /// <summary>
    /// Creates a service whose backend accepts every client identifier and answers each with a success carrying a
    /// non-empty provider message id.
    /// </summary>
    protected abstract IPushNotificationService CreateAcceptingService();

    /// <summary>
    /// Creates a service whose backend reports <paramref name="unregisteredClientIdentifier"/> as no longer
    /// registered and accepts every other client identifier with a non-empty provider message id.
    /// </summary>
    /// <param name="unregisteredClientIdentifier">The identifier the backend must report as unregistered.</param>
    protected abstract IPushNotificationService CreateServiceReportingUnregistered(string unregisteredClientIdentifier);

    /// <summary>
    /// Creates a provider-valid client identifier for the logical device <paramref name="name"/>. Providers whose
    /// client identifiers have structured syntax (such as Web Push's JSON subscription) override this to supply
    /// distinct valid identifiers per device name.
    /// </summary>
    protected virtual string CreateClientIdentifier(string name)
    {
        return name;
    }

    [Fact]
    public virtual async Task should_reject_a_null_client_identifier()
    {
        var service = CreateAcceptingService();

        var act = async () => await service.SendToDeviceAsync(null!, PushNotificationRequests.Valid(), AbortToken);

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public virtual async Task should_reject_an_empty_client_identifier()
    {
        var service = CreateAcceptingService();

        var act = async () => await service.SendToDeviceAsync("", PushNotificationRequests.Valid(), AbortToken);

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public virtual async Task should_reject_a_whitespace_client_identifier()
    {
        var service = CreateAcceptingService();

        var act = async () => await service.SendToDeviceAsync("   ", PushNotificationRequests.Valid(), AbortToken);

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public virtual async Task should_reject_a_null_request()
    {
        var service = CreateAcceptingService();

        var act = async () => await service.SendToDeviceAsync(CreateClientIdentifier("device-1"), null!, AbortToken);

        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public virtual async Task should_reject_a_blank_title()
    {
        var service = CreateAcceptingService();
        var request = PushNotificationRequests.Valid(title: "   ");

        var act = async () => await service.SendToDeviceAsync(CreateClientIdentifier("device-1"), request, AbortToken);

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public virtual async Task should_reject_a_blank_body()
    {
        var service = CreateAcceptingService();
        var request = PushNotificationRequests.Valid(body: "   ");

        var act = async () => await service.SendToDeviceAsync(CreateClientIdentifier("device-1"), request, AbortToken);

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public virtual Task should_reject_a_title_without_a_body()
    {
        return _ShouldReject(new PushNotificationRequest { Title = "Order shipped" });
    }

    [Fact]
    public virtual Task should_reject_a_body_without_a_title()
    {
        return _ShouldReject(new PushNotificationRequest { Body = "Your order is on its way." });
    }

    [Fact]
    public virtual Task should_reject_a_request_without_title_body_or_data()
    {
        return _ShouldReject(new PushNotificationRequest());
    }

    [Fact]
    public virtual Task should_reject_a_data_only_request_with_a_badge()
    {
        return _ShouldReject(PushNotificationRequests.DataOnly() with { Badge = 1 });
    }

    [Fact]
    public virtual Task should_reject_a_data_only_request_with_a_sound()
    {
        return _ShouldReject(PushNotificationRequests.DataOnly() with { Sound = "default" });
    }

    [Fact]
    public virtual Task should_reject_a_negative_badge()
    {
        return _ShouldReject(PushNotificationRequests.Valid() with { Badge = -1 });
    }

    [Fact]
    public virtual Task should_reject_a_negative_time_to_live()
    {
        return _ShouldReject(PushNotificationRequests.Valid() with { TimeToLive = TimeSpan.FromSeconds(-1) });
    }

    [Fact]
    public virtual async Task should_reject_a_blank_collapse_key()
    {
        await _ShouldReject(PushNotificationRequests.Valid() with { CollapseKey = "" });
        await _ShouldReject(PushNotificationRequests.Valid() with { CollapseKey = "   " });
    }

    [Fact]
    public virtual async Task should_reject_a_time_to_live_over_28_days()
    {
        var service = CreateAcceptingService();
        var device = CreateClientIdentifier("device-1");
        var request = PushNotificationRequests.Valid() with
        {
            TimeToLive = TimeSpan.FromDays(28) + TimeSpan.FromTicks(1),
        };

        var single = async () => await service.SendToDeviceAsync(device, request, AbortToken);
        var multicast = async () => await service.SendMulticastAsync([device], request, AbortToken);

        await single.Should().ThrowAsync<ArgumentOutOfRangeException>().WithMessage("*28 days*");
        await multicast.Should().ThrowAsync<ArgumentOutOfRangeException>().WithMessage("*28 days*");
    }

    [Fact]
    public virtual async Task should_accept_a_time_to_live_of_exactly_28_days()
    {
        var service = CreateAcceptingService();
        var request = PushNotificationRequests.Valid() with { TimeToLive = TimeSpan.FromDays(28) };

        var response = await service.SendToDeviceAsync(CreateClientIdentifier("device-1"), request, AbortToken);

        response.IsSucceeded().Should().BeTrue();
    }

    [Fact]
    public virtual async Task should_succeed_for_a_data_only_request()
    {
        var service = CreateAcceptingService();
        var device = CreateClientIdentifier("device-1");

        var response = await service.SendToDeviceAsync(device, PushNotificationRequests.DataOnly(), AbortToken);

        response.IsSucceeded().Should().BeTrue();
        response.ClientIdentifier.Should().Be(device);
    }

    [Fact]
    public virtual async Task should_reject_an_empty_multicast_list()
    {
        var service = CreateAcceptingService();

        var act = async () => await service.SendMulticastAsync([], PushNotificationRequests.Valid(), AbortToken);

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public virtual async Task should_reject_a_multicast_containing_a_blank_client_identifier()
    {
        var service = CreateAcceptingService();
        var valid = CreateClientIdentifier("device-1");

        var empty = async () =>
            await service.SendMulticastAsync([valid, ""], PushNotificationRequests.Valid(), AbortToken);
        var whitespace = async () =>
            await service.SendMulticastAsync([valid, "   "], PushNotificationRequests.Valid(), AbortToken);
        var nullEntry = async () =>
            await service.SendMulticastAsync([valid, null!], PushNotificationRequests.Valid(), AbortToken);

        await empty.Should().ThrowAsync<ArgumentException>();
        await whitespace.Should().ThrowAsync<ArgumentException>();
        await nullEntry.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public virtual async Task should_succeed_for_a_single_device()
    {
        var service = CreateAcceptingService();
        var device = CreateClientIdentifier("device-1");

        var response = await service.SendToDeviceAsync(device, PushNotificationRequests.Valid(), AbortToken);

        response.IsSucceeded().Should().BeTrue();
        response.ClientIdentifier.Should().Be(device);
        response.MessageId.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public virtual async Task should_succeed_for_every_device_of_a_multicast_in_input_order()
    {
        var service = CreateAcceptingService();
        string[] devices =
        [
            CreateClientIdentifier("device-1"),
            CreateClientIdentifier("device-2"),
            CreateClientIdentifier("device-3"),
        ];

        var result = await service.SendMulticastAsync(devices, PushNotificationRequests.Valid(), AbortToken);

        result.SuccessCount.Should().Be(3);
        result.FailureCount.Should().Be(0);
        result.Responses.Select(r => r.ClientIdentifier).Should().Equal(devices);
        result.Responses.Should().AllSatisfy(r => r.IsSucceeded().Should().BeTrue());
    }

    [Fact]
    public virtual async Task should_report_an_unregistered_device_of_a_multicast_in_input_order()
    {
        var device1 = CreateClientIdentifier("device-1");
        var device2 = CreateClientIdentifier("device-2");
        var device3 = CreateClientIdentifier("device-3");
        var service = CreateServiceReportingUnregistered(device2);
        string[] devices = [device1, device2, device3];

        var result = await service.SendMulticastAsync(devices, PushNotificationRequests.Valid(), AbortToken);

        result.SuccessCount.Should().Be(2);
        result.FailureCount.Should().Be(1);
        result.Responses.Select(r => r.ClientIdentifier).Should().Equal(devices);
        result.Responses[0].IsSucceeded().Should().BeTrue();
        result.Responses[1].IsUnregistered().Should().BeTrue();
        result.Responses[2].IsSucceeded().Should().BeTrue();
    }

    [Fact]
    public virtual async Task should_propagate_cancellation_of_a_single_send()
    {
        var service = CreateAcceptingService();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var act = async () =>
            await service.SendToDeviceAsync(
                CreateClientIdentifier("device-1"),
                PushNotificationRequests.Valid(),
                cts.Token
            );

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    private async Task _ShouldReject(PushNotificationRequest request)
    {
        var service = CreateAcceptingService();
        var device = CreateClientIdentifier("device-1");

        var single = async () => await service.SendToDeviceAsync(device, request, AbortToken);
        var multicast = async () => await service.SendMulticastAsync([device], request, AbortToken);

        await single.Should().ThrowAsync<ArgumentException>();
        await multicast.Should().ThrowAsync<ArgumentException>();
    }
}
