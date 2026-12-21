// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;

namespace Headless.Messaging.Internal;

/// <summary>
/// Parsed culture values from an inbound message envelope, ready for <see cref="ConsumeContext"/> and scope restore.
/// </summary>
internal readonly record struct ResolvedCulture(CultureInfo? Culture, CultureInfo? UICulture)
{
    public string? CultureName => Culture?.Name;

    public string? UICultureName => UICulture?.Name;

    public bool HasCulture => Culture is not null || UICulture is not null;
}
