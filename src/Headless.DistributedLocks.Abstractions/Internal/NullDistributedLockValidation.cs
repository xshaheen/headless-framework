// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.DistributedLocks;

internal static class NullDistributedLockValidation
{
    public static void ValidateResource(string resource)
    {
        Argument.IsNotNullOrWhiteSpace(resource);
        Argument.IsPortableKey(resource);
    }

    public static void ValidateLeaseId(string leaseId)
    {
        Argument.IsNotNullOrWhiteSpace(leaseId);
    }

    public static void ValidateAcquireOptions(DistributedLockAcquireOptions? options, bool allowInfinite)
    {
        if (options is null)
        {
            return;
        }

        if (options.AcquireTimeout is { } acquireTimeout && acquireTimeout != Timeout.InfiniteTimeSpan)
        {
            Argument.IsPositiveOrZero(acquireTimeout, paramName: nameof(options));
            Argument.IsLessThan(acquireTimeout.TotalMilliseconds, int.MaxValue, paramName: nameof(options));
        }

        if (options.TimeUntilExpires == Timeout.InfiniteTimeSpan)
        {
            if (!allowInfinite)
            {
                throw new ArgumentException(
                    "Distributed semaphore acquires require a finite timeUntilExpires; Timeout.InfiniteTimeSpan is not valid.",
                    nameof(options)
                );
            }

            if (options.Monitoring != LockMonitoringMode.None)
            {
                throw new ArgumentException(
                    "Lease monitoring requires a finite time until expiration.",
                    nameof(options)
                );
            }
        }
        else if (options.TimeUntilExpires is { } ttl)
        {
            Argument.IsPositive(ttl, paramName: nameof(options));
            Argument.IsLessThan(ttl.TotalMilliseconds, int.MaxValue, paramName: nameof(options));
        }

        if (!options.NotifyWaitersOnRelease)
        {
            Argument.IsTrue(
                options.AcquireTimeout == TimeSpan.Zero,
                $"{nameof(DistributedLockAcquireOptions.NotifyWaitersOnRelease)} = false requires "
                    + $"{nameof(DistributedLockAcquireOptions.AcquireTimeout)} = TimeSpan.Zero.",
                paramName: nameof(options)
            );
        }
    }

    public static void ValidateRenewTimeUntilExpires(TimeSpan? timeUntilExpires, bool allowInfinite)
    {
        if (timeUntilExpires is null)
        {
            return;
        }

        if (timeUntilExpires == Timeout.InfiniteTimeSpan)
        {
            if (!allowInfinite)
            {
                throw new ArgumentException(
                    "Distributed semaphore renewals require a finite timeUntilExpires; Timeout.InfiniteTimeSpan is not valid.",
                    nameof(timeUntilExpires)
                );
            }

            return;
        }

        var value = Argument.IsPositive(timeUntilExpires.Value, paramName: nameof(timeUntilExpires));
        Argument.IsLessThan(value.TotalMilliseconds, int.MaxValue, paramName: nameof(timeUntilExpires));
    }
}
