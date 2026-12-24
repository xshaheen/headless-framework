// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.ConfigurationSchema;

namespace Headless.Messaging.ClaimCheck;

/// <summary>Configures where claimed message bodies are stored and how long they are kept.</summary>
[PublicAPI]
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
    public ClaimCheckOptionsValidator()
    {
        RuleFor(x => x.Container).NotEmpty();
        RuleFor(x => x.Retention).GreaterThan(TimeSpan.Zero);
        RuleFor(x => x.StorageKey).Must(static key => key is null || !string.IsNullOrWhiteSpace(key));
        RuleFor(x => x.Cleanup.Interval).GreaterThan(TimeSpan.Zero);
    }
}
