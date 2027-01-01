// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.ConfigurationSchema;

namespace Headless.Notifications.Resend;

/// <summary>Configures how Resend delivery callbacks are verified.</summary>
[ConfigurationSchema(SectionPath)]
public sealed class ResendCallbackOptions
{
    /// <summary>
    /// The canonical configuration section path for Resend callback options (<c>Headless:Emails:ResendWebhook</c>).
    /// </summary>
    public const string SectionPath = "Headless:Emails:ResendWebhook";

    /// <summary>
    /// Gets or sets the signing secret of the Resend webhook endpoint (<c>whsec_...</c>), shown on the endpoint's page
    /// in the Resend dashboard. It is not the API key. Store it in user-secrets or a key vault; never commit it to
    /// source control.
    /// </summary>
    public required string SigningSecret { get; set; }

    /// <summary>Returns a diagnostics-safe description that never includes <see cref="SigningSecret"/>.</summary>
    public override string ToString()
    {
        return nameof(ResendCallbackOptions);
    }
}

internal sealed class ResendCallbackOptionsValidator : AbstractValidator<ResendCallbackOptions>
{
    private const string _Prefix = "whsec_";

    public ResendCallbackOptionsValidator()
    {
        RuleFor(x => x.SigningSecret)
            .Cascade(CascadeMode.Stop)
            .NotEmpty()
            .Must(_IsSigningSecret)
            .WithMessage("SigningSecret must be the webhook endpoint's signing secret (whsec_...), not the API key.");
    }

    private static bool _IsSigningSecret(string value)
    {
        var encoded = value.StartsWith(_Prefix, StringComparison.Ordinal) ? value[_Prefix.Length..] : value;

        // Base64 parsing skips white space, so a blank value parses to an empty key.
        return Convert.TryFromBase64String(encoded, new byte[encoded.Length], out var keyLength) && keyLength > 0;
    }
}
