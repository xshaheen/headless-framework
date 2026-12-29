// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.ConfigurationSchema;

namespace Headless.Dashboard;

/// <summary>
/// Configures authentication for dashboards.
/// </summary>
/// <remarks>
/// A chosen <see cref="Mode"/> and the credentials it needs are enforced by the internal FluentValidation validator
/// registered in the options pipeline with validation on start by every <c>AddDashboardAuthentication</c> overload.
/// </remarks>
[ConfigurationSchema(SectionPath, AllowNamedSections = true, ExclusionPaths = ["Host:Revalidate"])]
public sealed class DashboardAuthenticationOptions
{
    /// <summary>
    /// The canonical configuration section path for dashboard authentication options
    /// (<c>Headless:Dashboard:Authentication</c>). Named registrations bind
    /// <c>Headless:Dashboard:Authentication:{name}</c>.
    /// </summary>
    public const string SectionPath = "Headless:Dashboard:Authentication";

    /// <summary>
    /// Gets or sets the authentication mode. Required: it has no default, and a host that sets none does not start.
    /// A changed mode needs a restart: a running host refuses every request to the dashboard until then.
    /// </summary>
    /// <remarks>
    /// <see cref="DashboardAuthenticationMode.Anonymous"/> publishes the dashboard, so a host must name it. Setting
    /// <see cref="BasicCredentials"/> or <see cref="ApiKey"/> does not choose a mode.
    /// </remarks>
    public DashboardAuthenticationMode? Mode { get; set; }

    /// <summary>
    /// Gets or sets basic authentication credentials as a Base64-encoded username and password pair.
    /// </summary>
    public string? BasicCredentials { get; set; }

    /// <summary>
    /// Gets or sets the API key used for bearer token authentication.
    /// </summary>
    public string? ApiKey { get; set; }

    /// <summary>
    /// Gets or sets the settings that apply under <see cref="DashboardAuthenticationMode.Host"/>: the view and operate
    /// policies, the sign-in challenge scheme, and the session's cookie and lifetime. Other modes ignore them.
    /// </summary>
    public DashboardHostAuthenticationOptions Host { get; set; } = new();

    /// <summary>
    /// Gets a value indicating whether authentication is enabled: every mode but
    /// <see cref="DashboardAuthenticationMode.Anonymous"/>, an unset one included.
    /// </summary>
    public bool IsEnabled => Mode != DashboardAuthenticationMode.Anonymous;

    /// <summary>
    /// Gets a value indicating whether the dashboard can send a signed-out user to the host's sign-in: only host mode
    /// signs in through the host, and only when <see cref="DashboardHostAuthenticationOptions.ChallengeScheme"/> names
    /// the scheme to challenge or <see cref="DashboardHostAuthenticationOptions.SignInUrl"/> names the host page.
    /// </summary>
    public bool SignInAvailable =>
        Mode == DashboardAuthenticationMode.Host
        && (!string.IsNullOrEmpty(Host.ChallengeScheme) || !string.IsNullOrEmpty(Host.SignInUrl));
}

/// <summary>
/// Validates <see cref="DashboardAuthenticationOptions"/> instances by verifying that a defined
/// <see cref="DashboardAuthenticationMode"/> is selected and that the credentials it requires are present. Registered
/// with startup validation by <see cref="SetupDashboardAuthentication"/>.
/// </summary>
internal sealed class DashboardAuthenticationOptionsValidator : AbstractValidator<DashboardAuthenticationOptions>
{
    /// <summary>The message for a mode that is unset or is no defined value.</summary>
    internal const string ModeRequiredMessage =
        "Mode must be set to Anonymous, Basic, ApiKey, or Host. Anonymous serves the dashboard to everyone who can "
        + "reach it; a host that uses AddHeadlessDashboard calls WithNoAuth() for the same result.";

    public DashboardAuthenticationOptionsValidator()
    {
        RuleFor(x => x.Mode).NotNull().WithMessage(ModeRequiredMessage).IsInEnum().WithMessage(ModeRequiredMessage);

        RuleFor(x => x.BasicCredentials)
            .NotEmpty()
            .When(x => x.Mode == DashboardAuthenticationMode.Basic)
            .WithMessage("BasicCredentials is required for Basic authentication mode");

        RuleFor(x => x.BasicCredentials)
            .Must(_IsValidBasicCredentials)
            .When(x => x.Mode == DashboardAuthenticationMode.Basic && !string.IsNullOrEmpty(x.BasicCredentials))
            .WithMessage(
                "BasicCredentials must be Base64-encoded UTF-8 in 'username:password' form with a non-empty username."
            );

        RuleFor(x => x.ApiKey)
            .NotEmpty()
            .When(x => x.Mode == DashboardAuthenticationMode.ApiKey)
            .WithMessage("ApiKey is required for ApiKey authentication mode");

        RuleFor(x => x.Host)
            .NotNull()
            .SetValidator(new DashboardHostAuthenticationOptionsValidator())
            .When(x => x.Mode == DashboardAuthenticationMode.Host);
    }

    private static bool _IsValidBasicCredentials(string? credentials)
    {
        if (string.IsNullOrEmpty(credentials))
        {
            return false;
        }

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(credentials);
        }
        catch (FormatException)
        {
            return false;
        }

        var decoded = Encoding.UTF8.GetString(bytes);
        var separator = decoded.IndexOf(':', StringComparison.Ordinal);

        return separator > 0;
    }
}
