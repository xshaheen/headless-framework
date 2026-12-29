// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.ConfigurationSchema;
using MailKit.Security;

namespace Headless.Emails.Mailkit;

/// <summary>
/// Represents configuration options for the MailKit SMTP email sender.
/// </summary>
/// <remarks>
/// The properties use <see langword="set"/> rather than <see langword="init"/> deliberately: the
/// <c>UseMailkit(Action&lt;MailkitSmtpOptions&gt;)</c> overloads mutate an already-constructed instance inside
/// the options delegate, which <see langword="init"/>-only setters disallow. Do not change these back to
/// <see langword="init"/>.
/// </remarks>
[ConfigurationSchema(SectionPath, AllowNamedSections = true)]
public sealed class MailkitSmtpOptions
{
    /// <summary>
    /// The canonical configuration section path for MailKit SMTP options (<c>Headless:Emails:Mailkit</c>).
    /// Default registrations bind this section; named registrations bind <c>Headless:Emails:Mailkit:{name}</c>.
    /// </summary>
    public const string SectionPath = "Headless:Emails:Mailkit";

    /// <summary>Gets or sets the SMTP server hostname or IP address.</summary>
    public required string Server { get; set; }

    /// <summary>
    /// Gets or sets the SMTP username. Together with <see cref="Password"/>, determines whether
    /// authenticated SMTP is used. Leave <see langword="null"/> for anonymous relay.
    /// </summary>
    public string? User { get; set; }

    /// <summary>
    /// Gets or sets the SMTP password. Store it in user secrets or a key vault; do not commit it to
    /// source control.
    /// </summary>
    public string? Password { get; set; }

    /// <summary>Gets or sets the SMTP port. The default is 587 (submission with STARTTLS).</summary>
    public int Port { get; set; } = 587;

    /// <summary>
    /// Gets or sets the TLS negotiation strategy. The default is <see cref="SecureSocketOptions.StartTls"/>,
    /// the opportunistic upgrade used on port 587.
    /// </summary>
    /// <remarks>
    /// This is a deliberate full-fidelity pass-through of the MailKit type <see cref="SecureSocketOptions"/>:
    /// the whole TLS-negotiation vocabulary is exposed verbatim so no MailKit option is lost behind a lossy
    /// Headless wrapper. It intentionally couples this option to MailKit.
    /// </remarks>
    public SecureSocketOptions SocketOptions { get; set; } = SecureSocketOptions.StartTls;

    /// <summary>
    /// Gets or sets the connection and command timeout applied to each pooled SMTP client. The default is
    /// 30 seconds.
    /// </summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Gets or sets the maximum number of SMTP connections retained in the pool. The default is 10.
    /// The underlying object pool always keeps one fast-path slot, so <c>0</c> retains at most a single
    /// connection rather than disabling pooling entirely.
    /// </summary>
    public int MaxPoolSize { get; set; } = 10;

    /// <summary>
    /// Gets or sets how long a pooled connection may sit unused before the next send probes it with
    /// <c>NOOP</c>. The default is 30 seconds. <see cref="TimeSpan.Zero"/> probes before every send.
    /// </summary>
    /// <remarks>
    /// A connection used more recently than this skips the probe, which saves one SMTP round trip per send. If
    /// the server dropped that connection anyway, the send reconnects and retries once, but only when the
    /// failure came before the server accepted <c>MAIL FROM</c>, so the message never reached <c>DATA</c> and
    /// cannot be delivered twice. Set it below the server's idle timeout, which is commonly several minutes.
    /// </remarks>
    public TimeSpan IdleProbeThreshold { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Gets a value indicating whether both <see cref="User"/> and <see cref="Password"/> are non-empty,
    /// which means authenticated SMTP is used.
    /// </summary>
    public bool HasCredentials => !string.IsNullOrEmpty(User) && !string.IsNullOrEmpty(Password);

    /// <inheritdoc/>
    public override string ToString()
    {
        return $"SMTP: {Server}:{Port} (User: {User ?? "anonymous"})";
    }
}

internal sealed class MailkitSmtpOptionsValidator : AbstractValidator<MailkitSmtpOptions>
{
    public MailkitSmtpOptionsValidator()
    {
        RuleFor(x => x.Server).NotEmpty();
        RuleFor(x => x.Port).InclusiveBetween(1, 65535);
        RuleFor(x => x.SocketOptions).IsInEnum();
        // SmtpClient.Timeout is set from (int)Timeout.TotalMilliseconds; require >= 1ms to avoid truncation to 0 and cap at int.MaxValue.
        RuleFor(x => x.Timeout)
            .GreaterThanOrEqualTo(TimeSpan.FromMilliseconds(1))
            .LessThanOrEqualTo(TimeSpan.FromMilliseconds(int.MaxValue));
        RuleFor(x => x.MaxPoolSize).GreaterThanOrEqualTo(0);
        RuleFor(x => x.IdleProbeThreshold).GreaterThanOrEqualTo(TimeSpan.Zero);
        RuleFor(x => x)
            .Must(static o => string.IsNullOrEmpty(o.User) == string.IsNullOrEmpty(o.Password))
            .WithMessage(
                "User and Password must either both be set for authenticated SMTP or both be empty for anonymous relay."
            );
    }
}
