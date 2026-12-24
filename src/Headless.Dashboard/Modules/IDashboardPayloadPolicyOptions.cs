// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Dashboard;

/// <summary>
/// Marks a module's options as carrying a payload policy: the host policy a user must also pass to read the module's
/// stored payloads, such as message bodies and headers.
/// </summary>
/// <remarks>
/// Only a module that withholds payloads on every route that returns or searches them implements this, so a host
/// never sees a payload policy the module does not enforce. Every other module's payload permission is its view
/// permission.
/// </remarks>
internal interface IDashboardPayloadPolicyOptions
{
    /// <summary>
    /// Gets the host authorization policy a user must pass, beside the view policy, to read the module's payloads.
    /// When <see langword="null"/> or empty, the module's view policy applies.
    /// </summary>
    string? PayloadPolicy { get; }
}
