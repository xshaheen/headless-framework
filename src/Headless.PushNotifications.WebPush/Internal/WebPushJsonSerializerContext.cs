// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.PushNotifications.WebPush.Internal;

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(WebPushSubscriptionJson))]
internal sealed partial class WebPushJsonSerializerContext : JsonSerializerContext;

internal sealed class WebPushSubscriptionJson
{
    public string? Endpoint { get; set; }

    public WebPushSubscriptionKeysJson? Keys { get; set; }
}

internal sealed class WebPushSubscriptionKeysJson
{
    public string? P256dh { get; set; }

    public string? Auth { get; set; }
}
