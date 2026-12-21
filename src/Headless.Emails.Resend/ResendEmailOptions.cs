// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.ConfigurationSchema;

namespace Headless.Emails.Resend;

/// <summary>
/// Configuration options for the Resend REST API email sender.
/// </summary>
[PublicAPI]
[ConfigurationSchema(SectionPath, AllowNamedSections = true)]
public sealed class ResendEmailOptions
{
    /// <summary>
    /// The canonical configuration section path for Resend email options (<c>Headless:Emails:Resend</c>).
    /// Default registrations bind this section; named registrations bind <c>Headless:Emails:Resend:{name}</c>.
    /// </summary>
    public const string SectionPath = "Headless:Emails:Resend";

    /// <summary>
    /// Gets or sets the Resend API key (bearer token). Store in user-secrets or a key vault; never commit to
    /// source control.
    /// </summary>
    public required string ApiKey { get; set; }

    /// <summary>
    /// Gets or sets the Resend API base URL. Defaults to <c>https://api.resend.com</c>.
    /// </summary>
    public string BaseUrl { get; set; } = "https://api.resend.com";

    /// <summary>Returns a diagnostics-safe description that never includes <see cref="ApiKey"/>.</summary>
    public override string ToString()
    {
        return $"ResendEmail: {BaseUrl}";
    }
}

[UsedImplicitly]
internal sealed class ResendEmailOptionsValidator : AbstractValidator<ResendEmailOptions>
{
    public ResendEmailOptionsValidator()
    {
        RuleFor(x => x.ApiKey).NotEmpty();
        RuleFor(x => x.BaseUrl).NotEmpty().HttpsOnlyUrl();
    }
}
