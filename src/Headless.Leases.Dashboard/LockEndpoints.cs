// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers.Text;
using System.Text;
using Headless.Checks;
using Headless.Dashboard;
using Headless.DistributedLocks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Headless.Leases;

/// <summary>
/// The Leases module's distributed-lock reads at <c>{base}/api/leases/locks</c>: one page of the locks the provider
/// lists, and one lock. They call only the provider's list, count, and info members; none acquires, renews, or
/// releases a lock.
/// </summary>
/// <remarks>
/// The provider returns its whole list in one call, so each page request reads it once, sorts it by resource and lease
/// id, and returns the rows after the cursor. The cursor is the base64url JSON of the last resource and lease id of the
/// previous page.
/// </remarks>
internal sealed class LockEndpoints(LeasesServices services, TimeProvider timeProvider)
{
    internal const string MissingLocks =
        "No distributed lock provider is registered on this host. Call services.AddHeadlessDistributedLocks(...) "
        + "with a provider to show held locks.";

    internal const int PageSize = 100;

    private readonly LeasesServices _services = Argument.IsNotNull(services);
    private readonly TimeProvider _timeProvider = Argument.IsNotNull(timeProvider);

    public void Map(DashboardModuleEndpoints endpoints)
    {
        var routes = endpoints.Routes;

        routes.MapGet("/locks", _ListAsync);
        routes.MapGet("/locks/lock", _GetAsync);
    }

    private async Task<Results<JsonHttpResult<DistributedLockList>, ValidationProblem, ProblemHttpResult>> _ListAsync(
        string? after,
        CancellationToken cancellationToken
    )
    {
        if (!_services.HasLocks)
        {
            return NotRegistered();
        }

        LockCursor? afterCursor = null;

        if (!string.IsNullOrEmpty(after) && !TryDecodeCursor(after, out afterCursor))
        {
            return DashboardValidation.Problem(
                "after",
                DashboardValidation.FormatRule,
                "after must be the nextCursor of an earlier page."
            );
        }

        var readAt = _timeProvider.GetUtcNow();
        var all = await _services.Lock.ListActiveLocksAsync(cancellationToken).ConfigureAwait(false);
        var total = await _services.Lock.GetActiveLocksCountAsync(cancellationToken).ConfigureAwait(false);

        var sorted = all.Order(_LockOrder).ToList();
        var remaining = new List<(DistributedLockInfo Info, int Occurrence)>(Math.Min(sorted.Count, PageSize + 1));
        var occurrence = 0;

        for (var i = 0; i < sorted.Count; i++)
        {
            var info = sorted[i];
            occurrence =
                i > 0
                && string.Equals(sorted[i - 1].Resource, info.Resource, StringComparison.Ordinal)
                && string.Equals(sorted[i - 1].LeaseId, info.LeaseId, StringComparison.Ordinal)
                    ? occurrence + 1
                    : 0;

            if (afterCursor is not null && _CompareCursor(info.Resource, info.LeaseId, occurrence, afterCursor) <= 0)
            {
                continue;
            }

            remaining.Add((info, occurrence));

            if (remaining.Count > PageSize)
            {
                break;
            }
        }

        var pageCount = Math.Min(remaining.Count, PageSize);
        var page = new List<DistributedLockView>(pageCount);

        for (var i = 0; i < pageCount; i++)
        {
            var (info, entryOccurrence) = remaining[i];
            page.Add(DistributedLockView.From(info, FormatId(info.Resource, info.LeaseId, entryOccurrence)));
        }

        var next =
            remaining.Count > PageSize
                ? EncodeCursor(
                    remaining[PageSize - 1].Info.Resource,
                    remaining[PageSize - 1].Info.LeaseId,
                    remaining[PageSize - 1].Occurrence
                )
                : null;

        return TypedResults.Json(
            new DistributedLockList(page, next, total, readAt),
            LeasesDashboardJsonContext.Default.DistributedLockList
        );
    }

    private async Task<
        Results<JsonHttpResult<DistributedLockDetail>, NotFound, ValidationProblem, ProblemHttpResult>
    > _GetAsync(string? resource, string? leaseId, CancellationToken cancellationToken)
    {
        if (!_services.HasLocks)
        {
            return NotRegistered();
        }

        if (string.IsNullOrWhiteSpace(resource))
        {
            return DashboardValidation.Problem("resource", DashboardValidation.RequiredRule, "resource is required.");
        }

        try
        {
            Argument.IsPortableKey(resource);
        }
        catch (ArgumentException exception)
        {
            return DashboardValidation.Problem("resource", DashboardValidation.InvalidRule, exception.Message);
        }

        var readAt = _timeProvider.GetUtcNow();
        DistributedLockInfo? info;

        if (!string.IsNullOrEmpty(leaseId))
        {
            var all = await _services.Lock.ListActiveLocksAsync(cancellationToken).ConfigureAwait(false);
            info = all.FirstOrDefault(row =>
                string.Equals(row.Resource, resource, StringComparison.Ordinal)
                && string.Equals(row.LeaseId, leaseId, StringComparison.Ordinal)
            );
        }
        else
        {
            try
            {
                info = await _services.Lock.GetLockInfoAsync(resource, cancellationToken).ConfigureAwait(false);
            }
            catch (ArgumentException exception)
                when (string.Equals(exception.ParamName, "resource", StringComparison.Ordinal))
            {
                return DashboardValidation.Problem("resource", DashboardValidation.InvalidRule, exception.Message);
            }
        }

        if (info is null)
        {
            return TypedResults.NotFound();
        }

        return TypedResults.Json(
            new DistributedLockDetail(DistributedLockView.From(info, FormatId(info.Resource, info.LeaseId)), readAt),
            LeasesDashboardJsonContext.Default.DistributedLockDetail
        );
    }

    private static readonly Comparer<DistributedLockInfo> _LockOrder = Comparer<DistributedLockInfo>.Create(
        static (left, right) => _CompareKey(left.Resource, left.LeaseId, right.Resource, right.LeaseId)
    );

    private static int _CompareKey(string leftResource, string? leftLeaseId, string rightResource, string? rightLeaseId)
    {
        var byResource = string.CompareOrdinal(leftResource, rightResource);

        if (byResource != 0)
        {
            return byResource;
        }

        if (leftLeaseId is null)
        {
            return rightLeaseId is null ? 0 : -1;
        }

        return rightLeaseId is null ? 1 : string.CompareOrdinal(leftLeaseId, rightLeaseId);
    }

    private static int _CompareCursor(string resource, string? leaseId, int occurrence, LockCursor after)
    {
        var byKey = _CompareKey(resource, leaseId, after.Resource, after.LeaseId);

        return byKey != 0 ? byKey : occurrence.CompareTo(after.Occurrence);
    }

    private const string _RowIdPrefix = "@1.";

    /// <summary>
    /// Formats a self-describing, injection-free row id for a held lock carrying its resource, lease id (distinguishing
    /// <see langword="null" /> from <see cref="string.Empty" />), and duplicate occurrence index. The prefix keeps
    /// server-minted row ids unambiguous against raw lock resource names from palette links, and every holder keeps the
    /// same id across sibling releases and pages.
    /// </summary>
    internal static string FormatId(string resource, string? leaseId, int occurrence = 0) =>
        _RowIdPrefix + EncodeCursor(resource, leaseId, occurrence);

    internal static string EncodeCursor(string resource, string? leaseId = null, int occurrence = 0)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(
            new LockCursor(resource, leaseId, occurrence),
            LeasesDashboardJsonContext.Default.LockCursor
        );

        return Base64Url.EncodeToString(json);
    }

    internal static bool TryDecodeCursor(string value, [NotNullWhen(true)] out LockCursor? cursor)
    {
        cursor = null;

        try
        {
            var bytes = Base64Url.DecodeFromChars(value);
            var json = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(
                bytes
            );
            var parsed = JsonSerializer.Deserialize(json, LeasesDashboardJsonContext.Default.LockCursor);

            if (parsed is not { Resource.Length: > 0 } || parsed.Occurrence < 0)
            {
                return false;
            }

            cursor = parsed;

            return true;
        }
        catch (FormatException)
        {
            return false;
        }
        catch (JsonException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            // Invalid UTF-8 surfaces as DecoderFallbackException, an ArgumentException.
            return false;
        }
    }

    internal static ProblemHttpResult NotRegistered() =>
        TypedResults.Problem(
            detail: MissingLocks,
            statusCode: StatusCodes.Status404NotFound,
            title: "No distributed lock provider is registered"
        );
}
