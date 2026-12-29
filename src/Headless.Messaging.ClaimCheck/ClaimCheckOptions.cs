// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using FluentValidation;
using Headless.ConfigurationSchema;
using Headless.Messaging.ClaimCheck.Internal;

namespace Headless.Messaging.ClaimCheck;

/// <summary>Configures where claimed message bodies are stored and how long they are kept.</summary>
[ConfigurationSchema(SectionPath)]
public sealed class ClaimCheckOptions
{
    /// <summary>
    /// The canonical configuration section path for messaging claim-check options (<c>Headless:Messaging:ClaimCheck</c>).
    /// </summary>
    public const string SectionPath = "Headless:Messaging:ClaimCheck";

    /// <summary>
    /// Gets or sets the blob container claimed bodies are written to. Every publisher and consumer of a claimed message
    /// names the same container. Required.
    /// </summary>
    /// <remarks>
    /// Bodies are written under the <c>headless-claim-check/</c> prefix, so the container may hold other data: the
    /// cleanup pass and a lifecycle rule scoped to that prefix never reach it.
    /// </remarks>
    public string Container { get; set; } = "";

    /// <summary>
    /// Gets or sets how long a claimed body is kept after it is written. Required, and at least the longest replay
    /// window of the host's claimed messages: the longest of the failed-message expiry and the inbox retention of the
    /// host's consumers, plus the longest delivery deadline of its claimed lanes. Startup fails when it is shorter.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A publish whose delay or scheduled time, added to that window, would outlive the retention is refused before
    /// anything is written.
    /// </para>
    /// <para>
    /// Set the same retention on every host that shares the container, sized to the longest replay window of any of
    /// them: the one host that holds the cleanup duty deletes by its own retention.
    /// </para>
    /// </remarks>
    public TimeSpan Retention { get; set; }

    /// <summary>
    /// Gets or sets the service key of a keyed <c>IBlobStorage</c> registration to store bodies in, or
    /// <see langword="null"/> (the default) for the unkeyed registration.
    /// </summary>
    public string? StorageKey { get; set; }

    /// <summary>Gets the settings of the built-in pass that deletes bodies older than <see cref="Retention"/>.</summary>
    public ClaimCheckCleanupOptions Cleanup { get; } = new();
}

internal sealed class ClaimCheckOptionsValidator : AbstractValidator<ClaimCheckOptions>
{
    // ClusterDutyArguments caps duty names at 200 characters; the container is appended to DutyPrefix.
    internal static readonly int MaxContainerLength = 200 - ClaimCheckCleanupService.DutyPrefix.Length;

    private static readonly TimeSpan _MinCleanupInterval = TimeSpan.FromMilliseconds(1);
    private static readonly TimeSpan _MaxCleanupInterval = TimeSpan.FromMilliseconds(uint.MaxValue - 1);
    private static readonly TimeSpan _MaxRunDurationLimit = TimeSpan.FromMinutes(10);

    public ClaimCheckOptionsValidator()
    {
        RuleFor(x => x.Container)
            .NotEmpty()
            .MaximumLength(MaxContainerLength)
            .Must(_IsValidContainer)
            .WithMessage(
                "Container must be a single top-level container name without '/', '\\', surrounding white space, path traversal sequences, control characters, or unpaired surrogates."
            );
        RuleFor(x => x.Retention).GreaterThan(TimeSpan.Zero);
        RuleFor(x => x.StorageKey).Must(static key => key is null || !string.IsNullOrWhiteSpace(key));
        RuleFor(x => x.Cleanup.Interval)
            .InclusiveBetween(_MinCleanupInterval, _MaxCleanupInterval)
            .WithMessage(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Cleanup interval must be between {_MinCleanupInterval.TotalMilliseconds:0} ms and {_MaxCleanupInterval.TotalMilliseconds:0} ms."
                )
            );
        RuleFor(x => x.Cleanup.MaxBatchesPerRun)
            .InclusiveBetween(1, 1_000)
            .WithMessage("Cleanup.MaxBatchesPerRun must be between 1 and 1,000.");
        RuleFor(x => x.Cleanup.MaxRunDuration)
            .GreaterThan(TimeSpan.Zero)
            .LessThanOrEqualTo(_MaxRunDurationLimit)
            .WithMessage("Cleanup.MaxRunDuration must be greater than zero and at most 10 minutes.");
    }

    private static bool _IsValidContainer(string? container)
    {
        if (string.IsNullOrEmpty(container))
        {
            return true;
        }

        if (char.IsWhiteSpace(container[0]) || char.IsWhiteSpace(container[^1]))
        {
            return false;
        }

        if (
            container.Contains('/', StringComparison.Ordinal)
            || container.Contains('\\', StringComparison.Ordinal)
            || string.Equals(container, ".", StringComparison.Ordinal)
            || container.StartsWith("..", StringComparison.Ordinal)
            || container.EndsWith("..", StringComparison.Ordinal)
        )
        {
            return false;
        }

        for (var i = 0; i < container.Length; i++)
        {
            var c = container[i];
            if (char.IsControl(c))
            {
                return false;
            }

            if (char.IsHighSurrogate(c))
            {
                if (i + 1 >= container.Length || !char.IsLowSurrogate(container[i + 1]))
                {
                    return false;
                }

                i++;
            }
            else if (char.IsLowSurrogate(c))
            {
                return false;
            }
        }

        return true;
    }
}
