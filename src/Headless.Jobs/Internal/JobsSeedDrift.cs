// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs.Internal;

/// <summary>
/// Decides whether a seeded row drifted from its seed entry, the one rule every store's seed reconcile applies, so the
/// stores cannot disagree about when a row is restored or its payload rewritten.
/// </summary>
internal static class JobsSeedDrift
{
    /// <summary>
    /// Whether the seed must update <paramref name="stored"/> to match <paramref name="entry"/>: either a full
    /// schedule/payload/retirement restore (<see cref="RequiresScheduleReset"/>) or a metadata-only culture update
    /// (<see cref="CultureDiffers"/>).
    /// </summary>
    public static bool Differs(CronJobEntity stored, in CronSeedDefinition entry)
    {
        return RequiresScheduleReset(stored, entry) || CultureDiffers(stored, entry);
    }

    /// <summary>
    /// Whether the seed must bump <see cref="CronJobEntity.ScheduleRevision"/> and reset the schedule position of
    /// <paramref name="stored"/>: its schedule differs (see <see cref="ScheduleDiffers"/>), its payload drifted (see
    /// <see cref="PayloadDiffers"/>), or it was retired.
    /// </summary>
    public static bool RequiresScheduleReset(CronJobEntity stored, in CronSeedDefinition entry)
    {
        return ScheduleDiffers(stored, entry)
            || PayloadDiffers(stored, entry)
            || JobsSeedId.IsRetiredMarkerOf(stored.InitIdentifier, entry.Marker);
    }

    /// <summary>Whether the stored culture tags of <paramref name="stored"/> differ from <paramref name="entry"/>'s.</summary>
    public static bool CultureDiffers(CronJobEntity stored, in CronSeedDefinition entry)
    {
        return !string.Equals(stored.Culture, entry.Culture, StringComparison.Ordinal)
            || !string.Equals(stored.UICulture, entry.UICulture, StringComparison.Ordinal);
    }

    /// <summary>
    /// Whether the stored expression, time zone, or schedule policy of <paramref name="stored"/> differs from <paramref name="entry"/>'s.
    /// </summary>
    public static bool ScheduleDiffers(CronJobEntity stored, in CronSeedDefinition entry)
    {
        return !string.Equals(stored.Expression, entry.Expression, StringComparison.Ordinal)
            || !string.Equals(stored.TimeZoneId, entry.TimeZoneId, StringComparison.Ordinal)
            || !string.Equals(stored.SchedulePolicyName, entry.SchedulePolicyName, StringComparison.Ordinal);
    }

    /// <summary>
    /// Whether the seed must rewrite the stored job, payload, and contract version of <paramref name="stored"/> to
    /// match <paramref name="entry"/>.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> when the stored row names another job, whatever the entry: its payload and version then
    /// belong to that job's contract, so the seed restores the entry's job with the entry's own payload and version.
    /// <see langword="true"/> also when the workflow template hash differs.
    /// Otherwise <see langword="false"/> for an entry without a request hash, whose payload the seed never rewrites,
    /// and <see langword="true"/> when the stored contract version differs, when the stored payload has no canonical
    /// form, or when its canonical hash differs from the entry's.
    /// </returns>
    public static bool PayloadDiffers(CronJobEntity stored, in CronSeedDefinition entry)
    {
        if (
            !string.Equals(stored.Function, entry.Function, StringComparison.Ordinal)
            || !string.Equals(stored.WorkflowTemplateHash, entry.WorkflowTemplateHash, StringComparison.Ordinal)
        )
        {
            return true;
        }

        if (entry.RequestHash is null)
        {
            return false;
        }

        return !string.Equals(stored.ContractVersion, entry.ContractVersion, StringComparison.Ordinal)
            || !string.Equals(
                JobsHelper.TryComputeCanonicalRequestHash(stored.Request ?? []),
                entry.RequestHash,
                StringComparison.Ordinal
            );
    }
}
