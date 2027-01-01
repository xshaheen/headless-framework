// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Notifications;

/// <summary>
/// The application's own record a notification is about, such as an order or a receipt. It is stored on every send the
/// request creates, so the application can list what was sent for that record without a table of its own.
/// </summary>
/// <remarks>
/// It takes no part in deduplication: sends with different event identifiers can share one reference, and a duplicate
/// dispatch keeps the reference of the first. Both values are case-sensitive portable keys. Use identifiers only, never
/// an address or a name.
/// </remarks>
/// <param name="Kind">The kind of record (for example <c>receipt</c>), at most 64 characters.</param>
/// <param name="Id">The record's identifier within <paramref name="Kind"/>, at most 256 characters.</param>
public sealed record NotificationReference(string Kind, string Id);
