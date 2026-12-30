// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Cryptography;
using System.Text;

namespace Headless.Jobs;

internal static class JobIntentFingerprint
{
    internal const string Algorithm = "v1";

    internal static void Validate(TimeJobEntity job)
    {
        JobContract.ValidateName(job.Function);
        JobContract.ValidateVersion(job.ContractVersion);
        _ = new JobKeyScope(job.Function, job.TenantId);
        if (job.ParentId is not null || job.Children.Count != 0 || job.RunCondition is not null)
        {
            throw new NotSupportedException(
                "Keyed JobWorkflow scheduling and control are unsupported. A JobWorkflow is a static conditional continuation tree; schedule keyed work as a standalone time job."
            );
        }

        if (
            job.Status != JobStatus.Idle
            || job.Lease != default
            || job.CancelRequested
            || job.ExecutedAt is not null
            || job.RetryCount != 0
        )
        {
            throw new ArgumentException(
                "A keyed candidate must be new, pending, unclaimed work with no consumed attempts.",
                nameof(job)
            );
        }

        if (job.ScheduledAt is null)
        {
            throw new ArgumentException("Keyed scheduling requires a scheduled time.", nameof(job));
        }

        if (
            job.Retries < 0
            || job.RetryDelays?.Any(static value => value < TimeSpan.Zero) == true
            || !Enum.IsDefined(job.OnNodeDeath)
        )
        {
            throw new ArgumentException(
                "Keyed scheduling requires nonnegative retry counts and delays and a known node-death policy.",
                nameof(job)
            );
        }

        if (job.MaxLatenessTicks is { } ticks && (ticks <= 0 || ticks > JobContract.MaxSafeWaitTimeout.Ticks))
        {
            throw new ArgumentException(
                $"Keyed scheduling requires a maximum lateness that is positive and at most {JobContract.MaxSafeWaitTimeout}.",
                nameof(job)
            );
        }
    }

    internal static void Normalize(TimeJobEntity job)
    {
        Validate(job);
        var due = job.ScheduledAt!.Value;
        job.ScheduledAt = new DateTimeOffset(due.UtcTicks - (due.UtcTicks % 10), TimeSpan.Zero);
        job.Request = job.Request?.ToArray();
        job.RetryDelays = job.RetryDelays is { Length: > 0 } delays ? delays.ToArray() : null;
    }

    internal static bool Matches(TimeJobEntity candidate, TimeJobEntity current) =>
        string.Equals(
            Compute(candidate, current.FingerprintAlgorithm),
            current.IntentFingerprint,
            StringComparison.Ordinal
        );

    internal static string Compute(TimeJobEntity job, string? algorithm)
    {
        if (!string.Equals(algorithm, Algorithm, StringComparison.Ordinal))
        {
            throw new NotSupportedException(
                $"Unknown stored Jobs intent fingerprint algorithm '{algorithm}'. Migrate or explicitly replace that generation; it cannot be reinterpreted implicitly."
            );
        }

        // BinaryWriter little-endian integers; strings/bytes use signed Int32 UTF-8 byte lengths (-1 for null).
        // An explicit tag separates this encoding from any later algorithm. Payload bytes are never deserialized.
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true);
        _WriteBytes(writer, "headless-jobs-intent-v1"u8.ToArray());
        _WriteBytes(writer, Encoding.UTF8.GetBytes(job.ContractVersion));
        _WriteBytes(writer, job.Request);
        writer.Write(job.ScheduledAt!.Value.UtcTicks);

        writer.Flush();
        return Convert.ToHexStringLower(SHA256.HashData(buffer.GetBuffer().AsSpan(0, checked((int)buffer.Length))));
    }

    private static void _WriteBytes(BinaryWriter writer, byte[]? bytes)
    {
        writer.Write(bytes?.Length ?? -1);
        if (bytes is not null)
        {
            writer.Write(bytes);
        }
    }

    internal static void RejectOrdinaryMutation(TimeJobEntity job)
    {
        var pending = new Stack<TimeJobEntity>();
        var visited = new HashSet<TimeJobEntity>(ReferenceEqualityComparer.Instance);
        pending.Push(job);
        while (pending.TryPop(out var current))
        {
            if (!visited.Add(current))
            {
                continue;
            }

            RejectOrdinaryMetadata(current);

            foreach (var child in current.Children)
            {
                pending.Push(child);
            }
        }
    }

    internal static void RejectOrdinaryMetadata(TimeJobEntity job)
    {
        if (
            job.BusinessKey is not null
            || job.IntentFingerprint is not null
            || job.FingerprintAlgorithm is not null
            || job.Generation is not null
            || job.IsCurrentGeneration is not null
        )
        {
            throw new InvalidOperationException(
                "Keyed jobs and every historical generation are retained indefinitely. Ordinary add, update, reset, retry, and delete cannot change them; use generation-fenced keyed control."
            );
        }
    }

    internal static JobScheduleResult Result(TimeJobEntity? job, JobScheduleDisposition disposition) =>
        new(disposition, job?.Id, job?.Generation, job?.Status);
}
