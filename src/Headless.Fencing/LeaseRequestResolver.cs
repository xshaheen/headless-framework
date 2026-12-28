// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.MultiTenancy;
using Headless.Sql;
using Microsoft.Extensions.Options;

namespace Headless.Fencing;

/// <summary>
/// Validates a call's arguments and turns them into the lease key every entry point uses, so the autonomous and
/// enlisted surfaces cannot drift apart on what a valid lease is.
/// </summary>
internal sealed class LeaseRequestResolver(ICurrentTenant currentTenant, IOptionsMonitor<FencingOptions> options)
{
    // Every key part must be text every provider stores, compares, and returns unchanged, whichever provider this
    // host uses: a key one provider merges (trailing spaces on SQL Server), rejects (NUL on PostgreSQL), or rewrites
    // (an unpaired surrogate on SQL Server) would make the providers disagree about which lease a call names.

    /// <summary>Validates a grant's arguments and the current tenant, and returns the lease key.</summary>
    /// <exception cref="ArgumentException">The kind, resource, or current tenant id is invalid.</exception>
    public LeaseKey Resolve(string kind, string resource)
    {
        _ValidateKind(kind, nameof(kind));
        _ValidateResource(resource, nameof(resource));

        // Read on every call, never cached: the same singleton serves every tenant, and a caller may change tenant
        // between two calls.
        var tenantId = _NormalizeTenantId(currentTenant.Id, "The current tenant id", "tenantId");

        return new LeaseKey(tenantId, kind, resource);
    }

    /// <summary>
    /// Validates a lease handed back by the caller and returns its key. The lease's own tenant is used, not the
    /// current one, because the generation belongs to the identity it was granted under.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="lease" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">The lease's identity or generation is invalid.</exception>
    public static LeaseKey ResolveLease(FencedLease lease)
    {
        Argument.IsNotNull(lease);
        _ValidateKind(lease.Kind, nameof(lease));
        _ValidateResource(lease.Resource, nameof(lease));
        Argument.IsPositive(lease.Generation, "A lease generation must be positive.", nameof(lease));

        var tenantId = _NormalizeTenantId(lease.TenantId, "The lease's tenant id", nameof(lease));

        return new LeaseKey(tenantId, lease.Kind, lease.Resource);
    }

    /// <summary>
    /// Validates an operator lookup that names its tenant explicitly, and returns the lease key. The current tenant is
    /// never read.
    /// </summary>
    /// <exception cref="ArgumentException">The tenant id, kind, or resource is invalid.</exception>
    public static LeaseKey ResolveExplicit(string? tenantId, string kind, string resource)
    {
        _ValidateKind(kind, nameof(kind));
        _ValidateResource(resource, nameof(resource));

        return new LeaseKey(_NormalizeTenantId(tenantId, "The tenant id", nameof(tenantId)), kind, resource);
    }

    /// <summary>Validates an inspector query and returns the filter the store applies.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="query" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">A filter names a tenant, kind, or resource no lease can have.</exception>
    /// <exception cref="System.ComponentModel.InvalidEnumArgumentException">The state is not a defined value.</exception>
    public static LeaseListFilter ResolveQuery(FencedLeaseQuery query)
    {
        Argument.IsNotNull(query);
        Argument.IsInEnum(query.State, paramName: nameof(query));

        var tenantId = query.Tenant.IsAny
            ? null
            : _NormalizeTenantId(query.Tenant.TenantId, "The query's tenant id", nameof(query));

        if (query.Kind is not null)
        {
            _ValidateKind(query.Kind, nameof(query));
        }

        // An empty prefix matches every resource, so it is the same as no prefix: a cleared search box reads all.
        var prefix = string.IsNullOrEmpty(query.ResourcePrefix) ? null : query.ResourcePrefix;

        if (prefix is not null)
        {
            Argument.HasMaxLength(prefix, FencingFieldLimits.ResourceMaxLength, paramName: nameof(query));
            // A prefix may end where a resource has interior white space ("report " of "report 2026"), so only its
            // end is exempt from the key rules; a trailing character closes a surrogate pair the prefix may split.
            Argument.IsPortableKey(prefix + "x", paramName: nameof(query));
        }

        return new LeaseListFilter(tenantId, query.Kind, prefix, query.State);
    }

    /// <summary>Validates a list position handed back by the caller and returns the stored key it names.</summary>
    /// <exception cref="ArgumentException">The position names a tenant, kind, or resource no lease can have.</exception>
    public static LeaseKey ResolvePosition(FencedLeasePosition position)
    {
        Argument.IsNotNull(position);
        _ValidateKind(position.Kind, nameof(position));
        _ValidateResource(position.Resource, nameof(position));

        var tenantId = _NormalizeTenantId(position.TenantId, "The position's tenant id", nameof(position));

        return new LeaseKey(tenantId, position.Kind, position.Resource);
    }

    /// <summary>Validates the kind of a sweep or purge, which spans every tenant.</summary>
    /// <exception cref="ArgumentException"><paramref name="kind" /> is invalid.</exception>
    public static string ResolveKind(string kind)
    {
        _ValidateKind(kind, nameof(kind));

        return kind;
    }

    /// <summary>
    /// Checks a grant or renewal duration against the configured bounds and returns it truncated to whole
    /// microseconds, the finest resolution every provider stores, so a lease expires at the same offset from its
    /// grant whichever provider holds it.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="duration" /> is outside the bounds.</exception>
    [MustUse("use the truncated duration it returns")]
    public TimeSpan ValidateDuration(TimeSpan duration)
    {
        // Read on every call so a bound changed through options reload applies to the next grant.
        var current = options.CurrentValue;

        if (
            duration < current.MinimumLeaseDuration
            || duration > current.MaximumLeaseDuration
            || duration > FencingOptions.MaxAllowedLeaseDuration
        )
        {
            var maxBound =
                current.MaximumLeaseDuration < FencingOptions.MaxAllowedLeaseDuration
                    ? current.MaximumLeaseDuration
                    : FencingOptions.MaxAllowedLeaseDuration;

            throw new ArgumentOutOfRangeException(
                nameof(duration),
                duration,
                $"A lease duration must be between {current.MinimumLeaseDuration} and "
                    + $"{maxBound}; configure the bounds through FencingOptions."
            );
        }

        // Checked before truncating, so a duration a tick past the maximum is refused rather than rounded into range,
        // and re-checked after truncating so sub-microsecond durations never round down to zero or below the minimum.
        var truncated = SqlPortable.Truncate(duration);

        if (truncated < current.MinimumLeaseDuration || truncated < SqlPortable.TimestampPrecision)
        {
            throw new ArgumentOutOfRangeException(
                nameof(duration),
                duration,
                $"A lease duration truncated to microsecond precision ({truncated}) must be at least "
                    + $"{SqlPortable.TimestampPrecision} and at least {current.MinimumLeaseDuration}."
            );
        }

        return truncated;
    }

    /// <summary>Checks a renewal's progress against the size limits, before anything is written.</summary>
    /// <exception cref="ArgumentException"><paramref name="progress" /> exceeds a limit.</exception>
    public static LeaseProgress? ValidateProgress(LeaseProgress? progress)
    {
        if (progress is null)
        {
            return null;
        }

        if (progress.Payload.Length > FencingFieldLimits.ProgressMaxBytes)
        {
            throw new ArgumentException(
                $"A progress payload is {progress.Payload.Length} bytes; a renewal records at most "
                    + $"{FencingFieldLimits.ProgressMaxBytes}. Record a resume cursor, not the work's result.",
                nameof(progress)
            );
        }

        Argument.HasMaxLength(
            progress.Contract,
            FencingFieldLimits.ProgressContractMaxLength,
            paramName: nameof(progress)
        );
        Argument.IsPortableKey(progress.Contract, paramName: nameof(progress));

        return progress;
    }

    /// <summary>
    /// Checks a grant's options (the takeover choice and the holder) before anything is written.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="options" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">
    /// The holder is whitespace, exceeds its limit, or is not portable key text.
    /// </exception>
    /// <exception cref="System.ComponentModel.InvalidEnumArgumentException">The takeover is not a defined value.</exception>
    public static LeaseGrantOptions ValidateGrantOptions(LeaseGrantOptions options)
    {
        Argument.IsNotNull(options);
        Argument.IsInEnum(options.Takeover, paramName: nameof(options));

        if (options.Holder is not null)
        {
            // An empty or whitespace holder would match every other blank holder, so a retry could take a lease it
            // never held; null is the way to store no holder.
            Argument.IsNotNullOrWhiteSpace(options.Holder, paramName: nameof(options));
            Argument.HasMaxLength(options.Holder, FencingFieldLimits.HolderMaxLength, paramName: nameof(options));

            // The retry matches the stored holder ordinally, so a holder a provider cannot store unchanged (NUL, an
            // unpaired surrogate) would make a retried grant answer Held: the same rule as the lease's own key.
            Argument.IsPortableKey(options.Holder, paramName: nameof(options));
        }

        return options;
    }

    /// <summary>
    /// Checks a grant's options as <see cref="ValidateGrantOptions(LeaseGrantOptions)" /> does, against a holder limit
    /// the caller's table sets instead of <see cref="FencingFieldLimits.HolderMaxLength" />.
    /// </summary>
    /// <param name="options">The grant's options.</param>
    /// <param name="holderMaxLength">The longest holder the caller's holder column stores.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">
    /// The holder is whitespace, exceeds <paramref name="holderMaxLength" />, or is not portable key text.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="holderMaxLength" /> is not positive.</exception>
    /// <exception cref="System.ComponentModel.InvalidEnumArgumentException">The takeover is not a defined value.</exception>
    public static LeaseGrantOptions ValidateGrantOptions(LeaseGrantOptions options, int holderMaxLength)
    {
        Argument.IsNotNull(options);
        Argument.IsPositive(holderMaxLength);
        Argument.IsInEnum(options.Takeover, paramName: nameof(options));

        if (options.Holder is not null)
        {
            // As in the overload above: a blank holder would match every other blank holder.
            Argument.IsNotNullOrWhiteSpace(options.Holder, paramName: nameof(options));
            Argument.HasMaxLength(options.Holder, holderMaxLength, paramName: nameof(options));
            Argument.IsPortableKey(options.Holder, paramName: nameof(options));
        }

        return options;
    }

    internal static bool IsValidKind(string? kind)
    {
        if (string.IsNullOrWhiteSpace(kind) || kind.Length > FencingFieldLimits.KindMaxLength)
        {
            return false;
        }

        if (char.IsWhiteSpace(kind[0]) || char.IsWhiteSpace(kind[^1]))
        {
            return false;
        }

        for (var i = 0; i < kind.Length; i++)
        {
            var ch = kind[i];
            if (ch == '\0')
            {
                return false;
            }

            if (char.IsHighSurrogate(ch))
            {
                if (i + 1 >= kind.Length || !char.IsLowSurrogate(kind[i + 1]))
                {
                    return false;
                }

                i++;
            }
            else if (char.IsLowSurrogate(ch))
            {
                return false;
            }
        }

        return true;
    }

    private static void _ValidateKind(string kind, string paramName)
    {
        Argument.IsNotNullOrWhiteSpace(kind, paramName: paramName);
        Argument.HasMaxLength(kind, FencingFieldLimits.KindMaxLength, paramName: paramName);
        Argument.IsPortableKey(kind, paramName: paramName);
    }

    private static void _ValidateResource(string resource, string paramName)
    {
        Argument.IsNotNullOrWhiteSpace(resource, paramName: paramName);
        Argument.HasMaxLength(resource, FencingFieldLimits.ResourceMaxLength, paramName: paramName);
        Argument.IsPortableKey(resource, paramName: paramName);
    }

    private static string _NormalizeTenantId(string? tenantId, string what, string paramName)
    {
        if (tenantId is null)
        {
            // The host scope is its own lease namespace; single-tenant applications run here.
            return string.Empty;
        }

        // Empty is refused along with whitespace because the empty string is the stored host-scope key: accepting it
        // would merge a tenant's leases into the host's.
        Argument.IsTrue(
            !string.IsNullOrWhiteSpace(tenantId),
            $"{what} is empty or whitespace-only, so no lease can be keyed by it. Use a real tenant id, or null for the host scope.",
            paramName
        );

        if (tenantId.Length > FencingFieldLimits.TenantIdMaxLength)
        {
            throw new ArgumentException(
                $"{what} is {tenantId.Length} characters long; a lease key allows at most "
                    + $"{FencingFieldLimits.TenantIdMaxLength}.",
                paramName
            );
        }

        Argument.IsPortableKey(tenantId, paramName: paramName);

        return tenantId;
    }
}
