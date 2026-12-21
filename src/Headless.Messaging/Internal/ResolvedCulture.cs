// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;

namespace Headless.Messaging.Internal;

/// <summary>
/// Parsed culture values from an inbound message envelope, ready for <see cref="ConsumeContext"/> and scope restore.
/// </summary>
internal readonly record struct ResolvedCulture(CultureInfo? Culture, CultureInfo? UICulture)
{
    public string? CultureName => Culture is { Name.Length: > 0 } c ? c.Name : null;

    public string? UICultureName => UICulture is { Name.Length: > 0 } c ? c.Name : null;

    public bool HasCulture => CultureName is not null || UICultureName is not null;
}
