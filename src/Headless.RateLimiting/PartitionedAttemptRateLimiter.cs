// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Threading.RateLimiting;
using Headless.Checks;
using Headless.Primitives;
using Microsoft.Extensions.Logging;

namespace Headless.RateLimiting;

/// <summary>
/// Adapts <see cref="IAttemptLimiter" /> to <see cref="PartitionedRateLimiter{TResource}" /> so distributed attempt
/// budgets can be plugged directly into ASP.NET Core's rate-limiting middleware (or any other consumer of
/// <see cref="System.Threading.RateLimiting" />) with optional bounded store waits and fail-open load shedding.
/// </summary>
/// <typeparam name="TResource">The resource being rate-limited (for example <c>HttpContext</c>).</typeparam>
/// <remarks>
/// <para>
/// Synchronous <see cref="PartitionedRateLimiter{TResource}.AttemptAcquire" /> always returns an unacquired lease with
/// no retry metadata so callers such as ASP.NET Core's rate-limiting middleware fall through to
/// <see cref="PartitionedRateLimiter{TResource}.AcquireAsync" />, which performs the single asynchronous counter
/// increment.
/// </para>
/// <para>
/// When <c>partitionSelector</c> returns <see langword="null" /> for a resource, the request is admitted without
/// touching the counter store. Rejected leases expose <see cref="MetadataName.RetryAfter" /> from
/// <see cref="AttemptResult.RetryAfter" />, <see cref="RateLimitMetadataNames.Limit" /> from
/// <see cref="AttemptResult.Limit" />, and <see cref="RateLimitMetadataNames.Window" /> from
/// <see cref="AttemptQuota.Window" />.
/// </para>
/// <para>
/// Every acquisition charges exactly one attempt, so a <c>permitCount</c> other than 1 throws
/// <see cref="ArgumentOutOfRangeException" /> rather than miscounting the budget.
/// </para>
/// </remarks>
public sealed class PartitionedAttemptRateLimiter<TResource> : PartitionedRateLimiter<TResource>
{
    private static readonly RateLimitLease _Admitted = new AttemptRateLimitLease(isAcquired: true);
    private static readonly RateLimitLease _Deferred = new AttemptRateLimitLease(isAcquired: false);

    private readonly IAttemptLimiter _attemptLimiter;
    private readonly Func<TResource, AttemptPartition?> _partitionSelector;
    private readonly AttemptAcquireOptions _options;
    private readonly ILogger? _logger;

    /// <summary>Initializes a new <see cref="PartitionedAttemptRateLimiter{TResource}" />.</summary>
    /// <param name="attemptLimiter">The distributed attempt limiter backing each partition's counter.</param>
    /// <param name="partitionSelector">
    /// Selects the <see cref="AttemptPartition" /> to charge for a resource, or returns <see langword="null" /> to
    /// admit the resource without charging any budget.
    /// </param>
    /// <param name="options">Optional failure-handling and timeout settings. Defaults to fail-closed with no extra wait bound.</param>
    /// <param name="logger">Optional logger receiving structured warnings when the counter store fails or times out.</param>
    public PartitionedAttemptRateLimiter(
        IAttemptLimiter attemptLimiter,
        Func<TResource, AttemptPartition?> partitionSelector,
        PartitionedAttemptRateLimiterOptions? options = null,
        ILogger? logger = null
    )
    {
        _attemptLimiter = Argument.IsNotNull(attemptLimiter);
        _partitionSelector = Argument.IsNotNull(partitionSelector);

        var resolved = options ?? new PartitionedAttemptRateLimiterOptions();
        _options = new AttemptAcquireOptions
        {
            StoreFailureBehavior = resolved.StoreFailureBehavior,
            StoreTimeout = resolved.StoreTimeout,
            OnStoreUnavailable = resolved.OnStoreUnavailable,
        };
        _logger = logger;
    }

    /// <inheritdoc />
    public override RateLimiterStatistics? GetStatistics(TResource resource) => null;

    /// <inheritdoc />
    protected override RateLimitLease AttemptAcquireCore(TResource resource, int permitCount)
    {
        _EnsureSinglePermit(permitCount);

        return _Deferred;
    }

    /// <inheritdoc />
    protected override async ValueTask<RateLimitLease> AcquireAsyncCore(
        TResource resource,
        int permitCount,
        CancellationToken cancellationToken
    )
    {
        _EnsureSinglePermit(permitCount);

        var partition = _partitionSelector(resource);

        if (partition is null)
        {
            return _Admitted;
        }

        var attempt = await _options
            .ChargeAsync(
                _attemptLimiter,
                partition.Purpose,
                partition.Subject,
                partition.Quota,
                partitioned: true,
                _logger,
                cancellationToken
            )
            .ConfigureAwait(false);

        return attempt.IsAllowed
            ? _Admitted
            : new AttemptRateLimitLease(attempt.RetryAfter, attempt.Limit, partition.Quota.Window);
    }

    // IAttemptLimiter counts one attempt per call and has no availability probe, so a zero-permit check or a
    // multi-permit charge cannot be honored without lying about the budget.
    private static void _EnsureSinglePermit(int permitCount)
    {
        if (permitCount != 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(permitCount),
                permitCount,
                "PartitionedAttemptRateLimiter charges exactly one attempt per acquisition."
            );
        }
    }

    private sealed class AttemptRateLimitLease : RateLimitLease
    {
        private static readonly string[] _RejectedMetadataNames =
        [
            MetadataName.RetryAfter.Name,
            RateLimitMetadataNames.Limit,
            RateLimitMetadataNames.Window,
        ];

        private readonly bool _isAcquired;
        private readonly bool _hasMetadata;
        private readonly TimeSpan _retryAfter;
        private readonly int _limit;
        private readonly TimeSpan _window;

        public AttemptRateLimitLease(bool isAcquired)
        {
            _isAcquired = isAcquired;
        }

        public AttemptRateLimitLease(TimeSpan retryAfter, int limit, TimeSpan window)
        {
            _hasMetadata = true;
            _retryAfter = retryAfter;
            _limit = limit;
            _window = window;
        }

        public override bool IsAcquired => _isAcquired;

        public override IEnumerable<string> MetadataNames => _hasMetadata ? _RejectedMetadataNames : [];

        public override bool TryGetMetadata(string metadataName, out object? metadata)
        {
            if (_hasMetadata)
            {
                if (string.Equals(metadataName, MetadataName.RetryAfter.Name, StringComparison.Ordinal))
                {
                    metadata = _retryAfter;
                    return true;
                }

                if (string.Equals(metadataName, RateLimitMetadataNames.Limit, StringComparison.Ordinal))
                {
                    metadata = _limit;
                    return true;
                }

                if (string.Equals(metadataName, RateLimitMetadataNames.Window, StringComparison.Ordinal))
                {
                    metadata = _window;
                    return true;
                }
            }

            metadata = null;
            return false;
        }
    }
}

internal static partial class PartitionedAttemptRateLimiterLoggerExtensions
{
    [LoggerMessage(
        EventId = 1,
        EventName = "AttemptStoreUnavailable",
        Level = LogLevel.Warning,
        Message = "Attempt rate-limiter counter store failed ({FailureKind}) for purpose '{Purpose}' ({ExceptionType})."
    )]
    internal static partial void LogAttemptStoreUnavailable(
        this ILogger logger,
        string failureKind,
        string purpose,
        string exceptionType
    );

    [LoggerMessage(
        EventId = 2,
        EventName = "AttemptStoreUnavailableCallbackFailed",
        Level = LogLevel.Warning,
        Message = "OnStoreUnavailable callback failed for purpose '{Purpose}' ({ExceptionType})."
    )]
    internal static partial void LogAttemptStoreUnavailableCallbackFailed(
        this ILogger logger,
        string purpose,
        string exceptionType,
        Exception exception
    );
}
