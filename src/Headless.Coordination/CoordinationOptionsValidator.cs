// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.RegularExpressions;
using FluentValidation;

namespace Headless.Coordination;

internal sealed partial class CoordinationOptionsValidator : AbstractValidator<CoordinationOptions>
{
    public CoordinationOptionsValidator()
    {
        RuleFor(x => x.KeyPrefix).NotEmpty();

        RuleFor(x => x.ClusterName)
            .NotEmpty()
            .MaximumLength(CoordinationOptions.ClusterNameMaxLength)
            .Matches(ClusterNameRegex)
            .WithMessage("ClusterName may only contain letters, digits, '.', '_', ':', or '-'.");

        RuleFor(x => x.Role)
            .MaximumLength(CoordinationOptions.RoleMaxLength)
            .Must(_IsPortableText)
            .WithMessage("Role must not contain NUL characters or unpaired UTF-16 surrogates.")
            .When(x => x.Role is not null);

        RuleFor(x => x.HeartbeatInterval).GreaterThan(TimeSpan.Zero).LessThan(x => x.SuspicionThreshold);
        RuleFor(x => x.SuspicionThreshold).LessThan(x => x.DeadThreshold);
        RuleFor(x => x.DeadThreshold).GreaterThan(TimeSpan.Zero);

        // Strict ordering alone admits HeartbeatInterval=14s / DeadThreshold=16s — one dropped packet or GC
        // pause kills the node and triggers a cluster-wide reclaim of its work. Require the same style of
        // margin the DeadRetentionWindow rule below enforces: at least three beat attempts inside the window.
        RuleFor(x => x.DeadThreshold)
            .Must((options, value) => value >= options.HeartbeatInterval * 3)
            .WithMessage(
                "DeadThreshold must be at least three times HeartbeatInterval so a single missed or slow heartbeat cannot kill the node."
            );

        // The self-fence fires SelfFenceMargin before DeadThreshold; the window left must still span two beat intervals,
        // so a renewing node always gets at least one more beat in before it fences itself. Only an explicit margin can
        // break this: the derived default always leaves the window.
        RuleFor(x => x.SelfFenceMargin).GreaterThanOrEqualTo(TimeSpan.Zero);
        RuleFor(x => x.SelfFenceMargin)
            .Must(
                (options, value) =>
                    value is not { } margin || options.DeadThreshold - margin >= options.HeartbeatInterval * 2
            )
            .WithMessage("DeadThreshold minus SelfFenceMargin must be at least twice HeartbeatInterval.");

        RuleFor(x => x.DeadRetentionWindow)
            .Must((options, value) => value >= options.HeartbeatInterval * 2)
            .WithMessage("DeadRetentionWindow must be at least twice HeartbeatInterval.");

        RuleFor(x => x.MembershipLostBehavior).IsInEnum();
    }

    private static bool _IsPortableText(string? value)
    {
        if (value is null)
        {
            return true;
        }

        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];

            if (c == '\0')
            {
                return false;
            }

            if (char.IsHighSurrogate(c) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
            {
                i++;

                continue;
            }

            if (char.IsSurrogate(c))
            {
                return false;
            }
        }

        return true;
    }

    // Cluster names flow into Redis hash-tag keys and relational lock/identifier strings; restrict them to a
    // safe identifier set so quotes and control characters can never reach those surfaces.
    [GeneratedRegex(@"^[A-Za-z0-9._:-]+\z", RegexOptions.None, matchTimeoutMilliseconds: Timeout.Infinite)]
    private static partial Regex ClusterNameRegex { get; }
}
