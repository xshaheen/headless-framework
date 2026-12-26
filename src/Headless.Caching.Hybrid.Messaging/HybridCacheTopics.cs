// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;

namespace Headless.Caching;

internal static class HybridCacheTopics
{
    public static readonly SignalTopic<CacheInvalidationMessage> Invalidated = new(
        CacheInvalidationMessage.MessageName
    );
}
