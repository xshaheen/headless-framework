// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;

namespace Headless.Encryption;

/// <summary>
/// Lets the application refuse <see cref="IDataKeyManager.RetireAsync" /> while its stored blind indexes still use the
/// version, and clean up what pointed at the version once it is gone.
/// </summary>
/// <remarks>
/// <para>
/// The key store knows the versions, not which rows were hashed under them, so only the application can tell whether a
/// retirement would make rows stop matching. Register one guard per set of indexed columns with
/// <c>AddLookupKeyRetirementGuard&lt;TGuard&gt;()</c>. Each guard is resolved from a new scope on every retirement, so
/// it may take a scoped <c>DbContext</c>.
/// </para>
/// <para>
/// Once <c>EncryptionOptions.KeyCacheDuration</c> has elapsed since the rotation that superseded the version,
/// <see cref="IDataKeyManager.RetireAsync" /> sums <see cref="CountBlockingAsync" /> over every guard and throws
/// <see cref="LookupKeyInUseException" /> when the sum is above zero. Only then does it delete the version, and then it
/// calls <see cref="RetiredAsync" /> on every guard.
/// </para>
/// </remarks>
[PublicAPI]
public interface ILookupKeyRetirementGuard
{
    /// <summary>
    /// Counts the stored blind indexes of <paramref name="scope" /> that still need lookup-key
    /// <paramref name="version" />, or that may need it because their version is unknown.
    /// </summary>
    /// <param name="scope">The scope being retired: a tenant id, or <see cref="FieldContext.HostScope" />.</param>
    /// <param name="version">The lookup-key version being retired.</param>
    /// <param name="cancellationToken">Cancels the count; the retirement then fails and nothing is deleted.</param>
    /// <returns>
    /// How many rows block the retirement; zero lets it proceed. A negative count fails the retirement with
    /// <see cref="InvalidOperationException" />.
    /// </returns>
    Task<int> CountBlockingAsync(string scope, int version, CancellationToken cancellationToken);

    /// <summary>
    /// Called after <paramref name="version" /> of <paramref name="scope" /> is deleted, so the guard can clear values
    /// that referred to it, such as an index kept under the old version while a rehash ran.
    /// </summary>
    /// <param name="scope">The scope whose version was retired.</param>
    /// <param name="version">The retired lookup-key version.</param>
    /// <param name="cancellationToken">
    /// <see cref="CancellationToken.None" />: the version is already deleted, so the caller's cancellation no longer
    /// stops the cleanup.
    /// </param>
    /// <returns>A task that completes when the cleanup is done.</returns>
    /// <remarks>
    /// The version is already gone when this runs, so make it idempotent and safe to repeat later: when it throws,
    /// <see cref="IDataKeyManager.RetireAsync" /> still calls the other guards, then throws an
    /// <see cref="AggregateException" /> of the failures.
    /// </remarks>
    Task RetiredAsync(string scope, int version, CancellationToken cancellationToken);
}

/// <summary>
/// Thrown by <see cref="IDataKeyManager.RetireAsync" /> when an <see cref="ILookupKeyRetirementGuard" /> counts stored
/// blind indexes that still use the version. Nothing was deleted: finish the rehash and retire again.
/// </summary>
/// <param name="scope">The scope whose version was not retired.</param>
/// <param name="version">The lookup-key version still in use.</param>
/// <param name="blockingCount">How many stored indexes still use it, summed over every guard.</param>
[PublicAPI]
public sealed class LookupKeyInUseException(string scope, int version, long blockingCount)
    : InvalidOperationException(
        string.Create(
            CultureInfo.InvariantCulture,
            $"Lookup key version {version} of scope '{scope}' is still used by {blockingCount} stored blind index(es); finish the rehash before retiring it."
        )
    )
{
    /// <summary>Gets the scope whose version was not retired.</summary>
    public string Scope { get; } = scope;

    /// <summary>Gets the lookup-key version still in use.</summary>
    public int Version { get; } = version;

    /// <summary>Gets how many stored indexes still use the version, summed over every guard.</summary>
    public long BlockingCount { get; } = blockingCount;
}
