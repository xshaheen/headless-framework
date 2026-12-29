// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;

namespace Headless.Api.Identity;

#pragma warning disable MA0048 // Validator lives alongside its options class by repository convention.

/// <summary>
/// Options for <see cref="PasswordResetCodeProvider{TUser}"/>.
/// Inherits all TOTP settings from <see cref="TotpTokenProviderOptions"/> and sets the
/// default provider name to <c>"PasswordReset"</c>.
/// </summary>
public sealed class PasswordResetCodeProviderOptions : TotpTokenProviderOptions
{
    /// <summary>Default provider name (<c>"PasswordReset"</c>).</summary>
    public new const string DefaultName = "PasswordReset";

    /// <summary>Initializes options with the default name set to <see cref="DefaultName"/>.</summary>
    public PasswordResetCodeProviderOptions()
    {
        Name = DefaultName;
    }
}

internal sealed class PasswordResetCodeProviderOptionsValidator : AbstractValidator<PasswordResetCodeProviderOptions>
{
    public PasswordResetCodeProviderOptionsValidator()
    {
        Include(new TotpTokenProviderOptionsValidator());
    }
}
