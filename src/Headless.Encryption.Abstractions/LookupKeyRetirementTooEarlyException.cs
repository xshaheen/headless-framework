// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;

namespace Headless.Encryption;

/// <summary>
/// Thrown by <see cref="IDataKeyManager.RetireAsync" /> when <c>EncryptionOptions.KeyCacheDuration</c> has not yet
/// elapsed since the rotation that superseded the lookup-key version. Nothing was deleted: another host may still
/// hold the old version cached as active and write a blind index under it until <see cref="EarliestRetryAt" />.
/// </summary>
/// <param name="scope">The scope whose version was not retired.</param>
/// <param name="version">The lookup-key version whose cache window is still open.</param>
/// <param name="earliestRetryAt">The earliest UTC instant at which retiring the version may succeed.</param>
[PublicAPI]
public sealed class LookupKeyRetirementTooEarlyException(string scope, int version, DateTimeOffset earliestRetryAt)
    : InvalidOperationException(
        string.Create(
            CultureInfo.InvariantCulture,
            $"Lookup key version {version} of scope '{scope}' cannot be retired before {earliestRetryAt.ToUniversalTime():O} because another host may still hold it cached; retry at or after that time."
        )
    )
{
    /// <summary>Gets the scope whose version was not retired.</summary>
    public string Scope { get; } = scope;

    /// <summary>Gets the lookup-key version that cannot be retired yet.</summary>
    public int Version { get; } = version;

    /// <summary>Gets the earliest UTC instant at which retiring the version may succeed.</summary>
    public DateTimeOffset EarliestRetryAt { get; } = earliestRetryAt.ToUniversalTime();
}
