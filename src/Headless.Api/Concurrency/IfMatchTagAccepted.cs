// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Api;

/// <summary>
/// Marks a request whose <c>If-Match</c> tag the If-Match check accepted. It lives on the request's features, not in
/// the scoped <see cref="IIfMatchContext"/>, because an exception handler configured with
/// <c>CreateScopeForErrors</c> runs in a fresh service scope where that context is empty.
/// </summary>
internal sealed class IfMatchTagAccepted
{
    public static IfMatchTagAccepted Instance { get; } = new();

    private IfMatchTagAccepted() { }
}
