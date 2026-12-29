// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.Authentication.Internal;
using Headless.Hosting;

namespace Headless.Authentication;

#pragma warning disable MA0048 // Validator and nested policy type live alongside SessionOptions by repository convention.

/// <summary>Idle and absolute lifetime pair for one session lifetime class.</summary>
public sealed class SessionLifetimePolicy
{
    /// <summary>Maximum idle duration before the session expires without a refresh.</summary>
    public TimeSpan IdleLifetime { get; set; }

    /// <summary>Fixed absolute maximum lifetime from session creation, never extended by refresh.</summary>
    public TimeSpan AbsoluteLifetime { get; set; }
}

/// <summary>Configures single-row rotating session chains, lifetimes, grace-window policy, and refresh-token HMAC keys.</summary>
public sealed class SessionOptions
{
    /// <summary>Idle lifetime for <see cref="SessionLifetimeClass.Standard"/> sessions. Defaults to 7 days.</summary>
    public TimeSpan StandardIdleLifetime { get; set; } = TimeSpan.FromDays(7);

    /// <summary>Absolute lifetime for <see cref="SessionLifetimeClass.Standard"/> sessions. Defaults to 30 days.</summary>
    public TimeSpan StandardAbsoluteLifetime { get; set; } = TimeSpan.FromDays(30);

    /// <summary>Idle lifetime for <see cref="SessionLifetimeClass.Persistent"/> sessions. Defaults to 30 days.</summary>
    public TimeSpan PersistentIdleLifetime { get; set; } = TimeSpan.FromDays(30);

    /// <summary>Absolute lifetime for <see cref="SessionLifetimeClass.Persistent"/> sessions. Defaults to 90 days.</summary>
    public TimeSpan PersistentAbsoluteLifetime { get; set; } = TimeSpan.FromDays(90);

    /// <summary>Idle lifetime for <see cref="SessionLifetimeClass.ShortLived"/> sessions. Defaults to 1 hour.</summary>
    public TimeSpan ShortLivedIdleLifetime { get; set; } = TimeSpan.FromHours(1);

    /// <summary>Absolute lifetime for <see cref="SessionLifetimeClass.ShortLived"/> sessions. Defaults to 8 hours.</summary>
    public TimeSpan ShortLivedAbsoluteLifetime { get; set; } = TimeSpan.FromHours(8);

    /// <summary>Default lifetime for administrator impersonation sessions. Defaults to 1 hour.</summary>
    public TimeSpan DefaultImpersonationLifetime { get; set; } = TimeSpan.FromHours(1);

    /// <summary>Maximum allowed duration for an impersonation session. Defaults to 4 hours.</summary>
    public TimeSpan MaxImpersonationLifetime { get; set; } = TimeSpan.FromHours(4);

    /// <summary>
    /// Optional per-account-type lifetime overrides keyed by account type, then <see cref="SessionLifetimeClass"/>.
    /// </summary>
    public Dictionary<
        string,
        Dictionary<SessionLifetimeClass, SessionLifetimePolicy>
    > AccountTypeLifetimes { get; set; } = [with(StringComparer.OrdinalIgnoreCase)];

    /// <summary>
    /// Grace window after a rotation during which presenting the immediately preceding generation is handled by
    /// <see cref="GracePolicy"/> instead of triggering reuse revocation. Set to <see cref="TimeSpan.Zero"/> to
    /// disable grace tolerance. Defaults to 15 seconds.
    /// </summary>
    public TimeSpan GraceWindow { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// App policy for a concurrent refresh arriving with generation <c>current - 1</c> inside
    /// <see cref="GraceWindow"/>. Defaults to <see cref="SessionGracePolicy.Reissue"/>.
    /// </summary>
    public SessionGracePolicy GracePolicy { get; set; } = SessionGracePolicy.Reissue;

    /// <summary>
    /// How long revoked sessions are retained before <see cref="ISessionManager.PurgeExpiredAsync"/> removes them,
    /// keeping reuse detection active for stolen tokens. Defaults to 7 days.
    /// </summary>
    public TimeSpan RevokedRetention { get; set; } = TimeSpan.FromDays(7);

    /// <summary>
    /// Gets the bounded-batch draining limits applied by <see cref="IAuthenticationRetentionPurger.PurgeSessionsAsync"/>
    /// and the <c>authentication.sessions</c> retention target.
    /// </summary>
    public RetentionBatchOptions Retention { get; } = new();

    /// <summary>Identifier of the active HMAC pepper key for refresh tokens. Defaults to <c>"v1"</c>.</summary>
    public string ActiveKeyId { get; set; } = "v1";

    /// <summary>
    /// Active server-side pepper used to sign counter-derived refresh tokens. Must be at least 32 characters. Required.
    /// </summary>
    public string Pepper { get; set; } = string.Empty;

    /// <summary>Optional previous pepper keys keyed by key id, kept verifiable during zero-downtime key rotation.</summary>
    public Dictionary<string, string> PreviousPeppers { get; set; } = [with(StringComparer.Ordinal)];

    internal (TimeSpan Idle, TimeSpan Absolute) ResolveLifetimes(
        SessionLifetimeClass lifetimeClass,
        string? accountType,
        TimeSpan? customIdle,
        TimeSpan? customAbsolute
    )
    {
        var (idle, absolute) = lifetimeClass switch
        {
            SessionLifetimeClass.Persistent => (PersistentIdleLifetime, PersistentAbsoluteLifetime),
            SessionLifetimeClass.ShortLived => (ShortLivedIdleLifetime, ShortLivedAbsoluteLifetime),
            _ => (StandardIdleLifetime, StandardAbsoluteLifetime),
        };

        if (
            !string.IsNullOrWhiteSpace(accountType)
            && AccountTypeLifetimes.TryGetValue(accountType, out var perClass)
            && perClass.TryGetValue(lifetimeClass, out var policy)
        )
        {
            idle = policy.IdleLifetime;
            absolute = policy.AbsoluteLifetime;
        }

        if (customAbsolute is { } customAbs)
        {
            absolute = customAbs;
        }

        if (customIdle is { } customIdl)
        {
            idle = customIdl;
        }

        if (idle > absolute)
        {
            idle = absolute;
        }

        return (idle, absolute);
    }
}

internal sealed class SessionOptionsValidator : AbstractValidator<SessionOptions>
{
    public SessionOptionsValidator()
    {
        var minDuration = TimeSpan.FromMicroseconds(1);
        RuleFor(x => x.StandardIdleLifetime).GreaterThanOrEqualTo(minDuration);
        RuleFor(x => x.StandardAbsoluteLifetime).GreaterThanOrEqualTo(x => x.StandardIdleLifetime);
        RuleFor(x => x.PersistentIdleLifetime).GreaterThanOrEqualTo(minDuration);
        RuleFor(x => x.PersistentAbsoluteLifetime).GreaterThanOrEqualTo(x => x.PersistentIdleLifetime);
        RuleFor(x => x.ShortLivedIdleLifetime).GreaterThanOrEqualTo(minDuration);
        RuleFor(x => x.ShortLivedAbsoluteLifetime).GreaterThanOrEqualTo(x => x.ShortLivedIdleLifetime);
        RuleFor(x => x.DefaultImpersonationLifetime).GreaterThanOrEqualTo(minDuration);
        RuleFor(x => x.MaxImpersonationLifetime).GreaterThanOrEqualTo(x => x.DefaultImpersonationLifetime);
        RuleFor(x => x.GraceWindow)
            .Must(static window =>
                window == TimeSpan.Zero || (window >= TimeSpan.FromMicroseconds(1) && window <= TimeSpan.FromMinutes(5))
            )
            .WithMessage("SessionOptions.GraceWindow must be zero or between 1 microsecond and 5 minutes.");
        RuleFor(x => x.GracePolicy).IsInEnum();
        RuleFor(x => x.RevokedRetention)
            .GreaterThanOrEqualTo(TimeSpan.Zero)
            .LessThanOrEqualTo(RetentionBatchOptions.MaxRetentionWindow);
        RuleFor(x => x.Retention).NotNull().SetValidator(new RetentionBatchOptionsValidator());
        RuleFor(x => x.ActiveKeyId)
            .NotEmpty()
            .MaximumLength(SessionFieldLimits.KeyIdMaxLength)
            .Must(static id =>
                PortableField.IsValid(id, SessionFieldLimits.KeyIdMaxLength)
                && !id.Contains('.', StringComparison.Ordinal)
            )
            .WithMessage(
                "ActiveKeyId must be portable key text without leading/trailing whitespace, NUL, unpaired surrogates, or '.'."
            );
        RuleFor(x => x.Pepper)
            .NotEmpty()
            .MinimumLength(32)
            .WithMessage("SessionOptions.Pepper must be at least 32 characters.");
        RuleFor(x => x.PreviousPeppers).NotNull();
        RuleForEach(x => x.PreviousPeppers)
            .Must(
                (options, kvp) =>
                    PortableField.IsValid(kvp.Key, SessionFieldLimits.KeyIdMaxLength)
                    && !kvp.Key.Contains('.', StringComparison.Ordinal)
                    && !string.Equals(kvp.Key, options.ActiveKeyId, StringComparison.Ordinal)
                    && !string.IsNullOrWhiteSpace(kvp.Value)
                    && kvp.Value.Length >= 32
            )
            .WithMessage(
                "Each PreviousPeppers entry must have a distinct portable key id without '.' and a secret of at least 32 characters."
            );
        RuleFor(x => x.AccountTypeLifetimes).NotNull();
        RuleForEach(x => x.AccountTypeLifetimes)
            .Must(static kvp =>
                !string.IsNullOrWhiteSpace(kvp.Key)
                && kvp.Value is not null
                && kvp.Value.Values.All(static p =>
                    p is not null
                    && p.IdleLifetime >= TimeSpan.FromMicroseconds(1)
                    && p.AbsoluteLifetime >= p.IdleLifetime
                )
            )
            .WithMessage(
                "Each AccountTypeLifetimes entry must specify idle lifetime of at least 1 microsecond and absolute >= idle."
            );
    }
}
