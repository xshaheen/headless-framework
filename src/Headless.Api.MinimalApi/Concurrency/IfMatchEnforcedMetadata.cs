// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Api;

/// <summary>
/// Marks a Minimal API endpoint whose <see cref="RequireIfMatchAttribute"/> already has a check in front of it, so
/// <see cref="IfMatchMatcherPolicy"/> does not add a second one.
/// </summary>
internal sealed class IfMatchEnforcedMetadata
{
    public static readonly IfMatchEnforcedMetadata Instance = new();

    private IfMatchEnforcedMetadata() { }
}
