// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.PushNotifications;
using Headless.PushNotifications.Firebase;
using Headless.PushNotifications.Firebase.Internal;

namespace Tests;

/// <summary>
/// Runs the cross-provider <see cref="PushNotificationServiceConformanceTests"/> contract against the Firebase
/// service. Firebase-specific behavior (payload limits, reserved data keys, field mapping, 500-FID batching)
/// lives in <see cref="FcmPushNotificationServiceTests"/>.
/// </summary>
public sealed class FcmConformanceTests : PushNotificationServiceConformanceTests
{
    protected override IPushNotificationService CreateAcceptingService()
    {
        return _CreateService(unregisteredFid: null);
    }

    protected override IPushNotificationService CreateServiceReportingUnregistered(string unregisteredClientIdentifier)
    {
        return _CreateService(unregisteredClientIdentifier);
    }

    private static FcmPushNotificationService _CreateService(string? unregisteredFid)
    {
        var sender = Substitute.For<IFcmMessageSender>();

        // The service forwards the token without inspecting it, so the double stands in for the Firebase client and
        // cancels the way that client would.
        sender
            .SendAsync(Arg.Any<FcmMessage>(), Arg.Any<FcmTarget>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                ci.ArgAt<CancellationToken>(2).ThrowIfCancellationRequested();

                return Task.FromResult(_Outcome(ci.ArgAt<FcmTarget>(1).Value, unregisteredFid));
            });

        sender
            .SendBatchAsync(Arg.Any<FcmMessage>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                ci.ArgAt<CancellationToken>(2).ThrowIfCancellationRequested();
                IReadOnlyList<FcmSendResult> outcomes =
                [
                    .. ci.ArgAt<IReadOnlyList<string>>(1).Select(fid => _Outcome(fid, unregisteredFid)),
                ];

                return Task.FromResult(outcomes);
            });

        return new FcmPushNotificationService(sender, TimeProvider.System);
    }

    private static FcmSendResult _Outcome(string fid, string? unregisteredFid)
    {
        return new FcmSendResult
        {
            Response = string.Equals(fid, unregisteredFid, StringComparison.Ordinal)
                ? PushNotificationResponse.Unregistered(fid)
                : PushNotificationResponse.Succeeded(fid, $"projects/test/messages/{fid}"),
        };
    }
}
