// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Hosting;
using Headless.MultiTenancy;
using Headless.Sql;
using Microsoft.Extensions.Options;

namespace Headless.Idempotency;

/// <summary>
/// Validates a call's arguments and turns them into the record key and durations every entry point uses, so the
/// autonomous and enlisted surfaces cannot drift apart on what a valid admission is.
/// </summary>
internal sealed class IdempotencyRequestResolver(
    ICurrentTenant currentTenant,
    IOptionsMonitor<IdempotentOperationsOptions> options
)
{
    // Every key part must be text every provider stores, compares, and returns unchanged, whichever provider this
    // host uses: a key one provider merges (trailing spaces on SQL Server), rejects (NUL on PostgreSQL), or rewrites
    // (an unpaired surrogate on SQL Server) would make the providers disagree about which record a call names.

    /// <summary>Validates an admission's arguments and the current tenant, and returns the record key.</summary>
    /// <exception cref="ArgumentException">The key, fingerprint, contract, or current tenant id is invalid.</exception>
    public IdempotencyRecordKey ResolveAdmission(
        string key,
        IdempotencyFingerprint fingerprint,
        string? expectedContract
    )
    {
        _ValidateKey(key, nameof(key));
        ValidateFingerprint(fingerprint);

        if (expectedContract is not null)
        {
            ValidateContract(expectedContract, nameof(expectedContract));
        }

        // Read on every call, never cached: the same singleton serves every tenant, and a caller may change tenant
        // between two calls.
        var tenantId = _NormalizeTenantId(currentTenant.Id, "The current tenant id", "tenantId");

        return new IdempotencyRecordKey(tenantId, key);
    }

    /// <summary>
    /// Validates an admission handed back by the caller and returns its record key. The admission's own tenant is
    /// used, not the current one, because the record belongs to the identity it was admitted under.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="admission" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">The admission is not admitted, or its identity is invalid.</exception>
    public static IdempotencyRecordKey ResolveAdmitted(IdempotentAdmission admission)
    {
        Argument.IsNotNull(admission);

        if (!admission.IsAdmitted)
        {
            throw new ArgumentException(
                "Only an admitted operation can be completed, released, renewed, or fenced; this admission is "
                    + $"{admission.Disposition}.",
                nameof(admission)
            );
        }

        _ValidateKey(admission.Key.Key, nameof(admission));
        var tenantId = _NormalizeTenantId(admission.Key.TenantId, "The admission's tenant id", nameof(admission));

        return new IdempotencyRecordKey(tenantId, admission.Key.Key);
    }

    /// <summary>Validates a peek's key and the current tenant, and returns the record key.</summary>
    /// <exception cref="ArgumentException">The key or current tenant id is invalid.</exception>
    public IdempotencyRecordKey ResolvePeek(string key)
    {
        _ValidateKey(key, nameof(key));

        // Read on every call, never cached: the same singleton serves every tenant, and a caller may change tenant
        // between two calls.
        var tenantId = _NormalizeTenantId(currentTenant.Id, "The current tenant id", "tenantId");

        return new IdempotencyRecordKey(tenantId, key);
    }

    /// <summary>Validates a key-based replacement's arguments and the current tenant, returning the record key.</summary>
    /// <exception cref="ArgumentException">The key, contract, expected contract, or current tenant id is invalid.</exception>
    public IdempotencyRecordKey ResolveReplaceByKey(string key, string contract, string? expectedContract)
    {
        _ValidateKey(key, nameof(key));
        ValidateContract(contract, nameof(contract));

        if (expectedContract is not null)
        {
            ValidateContract(expectedContract, nameof(expectedContract));
        }

        var tenantId = _NormalizeTenantId(currentTenant.Id, "The current tenant id", "tenantId");

        return new IdempotencyRecordKey(tenantId, key);
    }

    /// <summary>Validates a tag-based replacement's arguments and the current tenant, returning the normalized tenant id.</summary>
    /// <exception cref="ArgumentException">The tag, contract, expected contract, or current tenant id is invalid.</exception>
    public string ResolveReplaceByTag(string tag, string contract, string? expectedContract)
    {
        ValidateTag(tag, nameof(tag));
        ValidateContract(contract, nameof(contract));

        if (expectedContract is not null)
        {
            ValidateContract(expectedContract, nameof(expectedContract));
        }

        return _NormalizeTenantId(currentTenant.Id, "The current tenant id", "tenantId");
    }

    /// <summary>Validates and deduplicates a caller's tag collection.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="tags" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">The collection is empty, exceeds the limit, or contains an invalid tag.</exception>
    public static IReadOnlyList<string> ValidateTags(IReadOnlyCollection<string> tags)
    {
        Argument.IsNotNull(tags);

        if (tags.Count == 0)
        {
            throw new ArgumentException("At least one tag must be provided.", nameof(tags));
        }

        if (tags.Count > IdempotencyFieldLimits.MaxTagsPerCall)
        {
            throw new ArgumentException(
                $"At most {IdempotencyFieldLimits.MaxTagsPerCall} tags may be added in a single call; got {tags.Count}.",
                nameof(tags)
            );
        }

        var seen = new HashSet<string>(tags.Count, StringComparer.Ordinal);
        var result = new List<string>(tags.Count);

        foreach (var tag in tags)
        {
            ValidateTag(tag, nameof(tags));

            if (seen.Add(tag))
            {
                result.Add(tag);
            }
        }

        return result;
    }

    /// <summary>Validates a single record tag.</summary>
    /// <exception cref="ArgumentException"><paramref name="tag" /> is invalid.</exception>
    public static void ValidateTag(string tag, string paramName)
    {
        IdempotencyTagValidation.ValidateTag(tag, paramName);
    }

    /// <summary>Refuses a fingerprint whose algorithm this version cannot compare or whose digest cannot be stored.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="fingerprint" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">The fingerprint's algorithm is unknown or its digest is too long.</exception>
    public static void ValidateFingerprint(IdempotencyFingerprint fingerprint)
    {
        Argument.IsNotNull(fingerprint);

        if (!IdempotencyFingerprint.IsKnownAlgorithm(fingerprint.Algorithm))
        {
            throw new ArgumentException(
                $"Fingerprint algorithm '{fingerprint.Algorithm}' is not one this version can compare; compute the "
                    + "fingerprint with IdempotencyFingerprint.Compute.",
                nameof(fingerprint)
            );
        }

        if (fingerprint.Hash.Length > IdempotencyFieldLimits.FingerprintMaxLength)
        {
            throw new ArgumentException(
                $"A fingerprint digest is at most {IdempotencyFieldLimits.FingerprintMaxLength} bytes.",
                nameof(fingerprint)
            );
        }
    }

    /// <summary>Validates a result contract tag.</summary>
    /// <exception cref="ArgumentException"><paramref name="contract" /> is invalid.</exception>
    public static void ValidateContract(string contract, string paramName)
    {
        Argument.IsNotNullOrWhiteSpace(contract, paramName: paramName);
        Argument.HasMaxLength(contract, IdempotencyFieldLimits.ContractMaxLength, paramName: paramName);
        Argument.IsPortableKey(contract, paramName: paramName);
    }

    /// <summary>Validates a recovery point's name, state, and contract tag.</summary>
    /// <exception cref="ArgumentException">The name, state, or contract is invalid or too long.</exception>
    public static void ValidateRecoveryPoint(string point, ReadOnlyMemory<byte> state, string contract)
    {
        Argument.IsNotNullOrWhiteSpace(point);
        Argument.HasMaxLength(point, IdempotencyFieldLimits.RecoveryPointMaxLength);
        Argument.IsPortableKey(point);
        ValidateContract(contract, nameof(contract));

        if (state.Length > IdempotencyFieldLimits.RecoveryStateMaxLength)
        {
            throw new ArgumentException(
                $"A recovery point's state is at most {IdempotencyFieldLimits.RecoveryStateMaxLength} bytes; it is "
                    + $"{state.Length}. Keep larger resume data in the operation's own storage and record where it is.",
                nameof(state)
            );
        }
    }

    /// <summary>Gets the options as they stand now, read on every access so a reload shows at once.</summary>
    public IdempotentOperationsOptions CurrentOptions => options.CurrentValue;

    /// <summary>
    /// Returns an admission or renewal lease duration, the caller's or the configured default, checked against the
    /// configured bounds and truncated to whole microseconds, the finest resolution every provider stores, so a lease
    /// expires at the same offset from its admission whichever provider holds it.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="leaseDuration" /> is outside the bounds.</exception>
    public TimeSpan LeaseDuration(TimeSpan? leaseDuration)
    {
        // Read on every call so bounds and the default changed through options reload apply to the next call.
        var current = options.CurrentValue;
        var value = leaseDuration ?? current.DefaultLeaseDuration;

        if (
            value < current.MinimumLeaseDuration
            || value > current.MaximumLeaseDuration
            || value > RetentionBatchOptions.MaxRetentionWindow
        )
        {
            throw new ArgumentOutOfRangeException(
                nameof(leaseDuration),
                value,
                $"A lease duration must be between {current.MinimumLeaseDuration} and "
                    + $"{current.MaximumLeaseDuration}; configure the bounds through IdempotentOperationsOptions."
            );
        }

        // Checked before truncating, so a duration a tick past the maximum is refused rather than rounded into range,
        // and checked after truncating so a sub-microsecond value cannot become a zero-duration expired lease.
        var truncated = SqlPortable.Truncate(value);
        Argument.IsPositive(truncated, paramName: nameof(leaseDuration));

        return truncated;
    }

    /// <summary>
    /// Returns the retention to apply, the caller's or the configured default, truncated to whole microseconds like a
    /// lease duration.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="retention" /> is under one microsecond or exceeds <see cref="RetentionBatchOptions.MaxRetentionWindow" />.
    /// </exception>
    public TimeSpan Retention(TimeSpan? retention)
    {
        // Read on every call so a default changed through options reload applies to the next admission. Checked before
        // truncating so a value past the ceiling is refused rather than rounded into range, and checked after
        // truncating so a retention that would truncate to nothing is refused rather than stored already past.
        var raw = retention ?? options.CurrentValue.DefaultRetention;

        if (raw > RetentionBatchOptions.MaxRetentionWindow)
        {
            throw new ArgumentOutOfRangeException(
                nameof(retention),
                raw,
                $"A retention must not exceed {RetentionBatchOptions.MaxRetentionWindow}."
            );
        }

        var value = SqlPortable.Truncate(raw);
        Argument.IsPositive(value, paramName: nameof(retention));

        return value;
    }

    private static void _ValidateKey(string key, string paramName)
    {
        Argument.IsNotNullOrWhiteSpace(key, paramName: paramName);
        Argument.HasMaxLength(key, IdempotencyFieldLimits.KeyMaxLength, paramName: paramName);
        Argument.IsPortableKey(key, paramName: paramName);
    }

    private static string _NormalizeTenantId(string? tenantId, string what, string paramName)
    {
        if (tenantId is null)
        {
            // The host scope is its own key namespace; single-tenant applications run here.
            return string.Empty;
        }

        // Empty is refused along with whitespace because the empty string is the stored host-scope key: accepting it
        // would merge a tenant's records into the host's.
        Argument.IsTrue(
            !string.IsNullOrWhiteSpace(tenantId),
            $"{what} is empty or whitespace-only, so no idempotency record can be keyed by it. Use a real tenant id, or null for the host scope.",
            paramName
        );

        if (tenantId.Length > IdempotencyFieldLimits.TenantIdMaxLength)
        {
            throw new ArgumentException(
                $"{what} is {tenantId.Length} characters long; an idempotency key allows at most "
                    + $"{IdempotencyFieldLimits.TenantIdMaxLength}.",
                paramName
            );
        }

        Argument.IsPortableKey(tenantId, paramName: paramName);

        return tenantId;
    }
}
