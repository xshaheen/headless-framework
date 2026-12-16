// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.Extensions.DependencyInjection;

namespace Headless.Messaging;

/// <summary>Resolves the <see cref="IBus"/> used for optional framework announcements.</summary>
internal static class OptionalAnnouncementBus
{
    /// <summary>
    /// Returns the host's <see cref="IBus"/> when optional Bus announcements may publish, or <see langword="null"/>
    /// when no <see cref="IBus"/> is registered or the default messaging transport does not carry Bus.
    /// </summary>
    /// <remarks>
    /// When <c>AddHeadlessMessaging</c> is absent, any manually registered <see cref="IBus"/> is preserved. When
    /// <c>AddHeadlessMessaging</c> is present, the default transport's Bus support governs publication; a named Bus
    /// transport never satisfies the default check.
    /// </remarks>
    public static IBus? Resolve(IServiceProvider serviceProvider)
    {
        if (serviceProvider.GetService<IOptionalBusAnnouncementGate>() is { IsDefaultBusSupported: false })
        {
            return null;
        }

        return serviceProvider.GetService<IBus>();
    }
}
