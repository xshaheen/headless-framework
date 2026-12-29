// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;

namespace Headless.DistributedLocks;

internal static class DistributedLockTopics
{
    public static readonly SignalTopic<DistributedLockReleased> Released = new(DistributedLockReleased.MessageName);
}
