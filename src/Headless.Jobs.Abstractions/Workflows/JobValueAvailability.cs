// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>
/// Availability of a persisted step result or checkpoint value read from the Jobs store.
/// </summary>
[PublicAPI]
public enum JobValueAvailability
{
    /// <summary>No value exists, or the caller is not authorized to read the named step.</summary>
    Missing = 0,

    /// <summary>
    /// A value exists under the requested name, but its stored contract version does not match the requested key's
    /// version. The payload is never deserialized.
    /// </summary>
    Incompatible = 1,

    /// <summary>A value matching the requested name and version was found and deserialized.</summary>
    Available = 2,
}
