// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;

namespace Headless.Api.Identity;

#pragma warning disable MA0048 // Validator lives alongside its options class by repository convention.

/// <summary>
/// Options for <see cref="EmailConfirmationCodeProvider{TUser}"/>.
/// Inherits all TOTP settings from <see cref="TotpTokenProviderOptions"/> and sets the
/// default provider name to <c>"EmailConfirmation"</c>.
/// </summary>
public sealed class EmailConfirmationCodeProviderOptions : TotpTokenProviderOptions
{
    /// <summary>Default provider name (<c>"EmailConfirmation"</c>).</summary>
    public new const string DefaultName = "EmailConfirmation";

    /// <summary>Initializes options with the default name set to <see cref="DefaultName"/>.</summary>
    public EmailConfirmationCodeProviderOptions()
    {
        Name = DefaultName;
    }
}

internal sealed class EmailConfirmationCodeProviderOptionsValidator
    : AbstractValidator<EmailConfirmationCodeProviderOptions>
{
    public EmailConfirmationCodeProviderOptionsValidator()
    {
        Include(new TotpTokenProviderOptionsValidator());
    }
}
