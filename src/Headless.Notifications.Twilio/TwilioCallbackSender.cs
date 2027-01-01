// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Notifications.Twilio;

/// <summary>One Twilio sender whose status callbacks are accepted.</summary>
/// <param name="Name">The name of the sender, or <see langword="null"/> for the default one.</param>
internal sealed record TwilioCallbackSender(string? Name);
