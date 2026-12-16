// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Messaging;

/// <summary>
/// Reports whether the host's default messaging transport can publish optional Bus announcements.
/// </summary>
/// <remarks>
/// Registered by <c>AddHeadlessMessaging</c> so optional-announcement modules can skip sends on a Queue-only default
/// transport without taking a dependency on <c>Headless.Messaging</c> or instantiating transport connections.
/// </remarks>
internal interface IOptionalBusAnnouncementGate
{
    /// <summary>Whether the host's default messaging transport supports Bus delivery.</summary>
    bool IsDefaultBusSupported { get; }
}
