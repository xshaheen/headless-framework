// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace ConformanceHost;

/// <summary>
/// The <c>Conformance</c> configuration section. Pass overrides on the command line, for example
/// <c>--Conformance:AllowedOrigin=http://localhost:5173 --Conformance:AccessTokenLifetime=00:00:02</c>.
/// </summary>
public sealed class ConformanceSettings
{
    /// <summary>The one browser origin CORS admits, with credentials. Default <c>http://localhost:5173</c>.</summary>
    public string AllowedOrigin { get; set; } = "http://localhost:5173";

    /// <summary>The only user the sign-in endpoint accepts.</summary>
    public string UserName { get; set; } = "conformance";

    /// <summary>The password of <see cref="UserName"/>. A test fixture value, never a real credential.</summary>
    public string Password { get; set; } = "conformance-password";

    /// <summary>How long an access token lives. Short, so a test sees one expire. Default five seconds.</summary>
    public TimeSpan AccessTokenLifetime { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>How long a refresh token lives. Default one hour.</summary>
    public TimeSpan RefreshTokenLifetime { get; set; } = TimeSpan.FromHours(1);

    /// <summary>
    /// The idempotency lease, which bounds the <c>Retry-After</c> of an in-flight 409, so a client waiting it out
    /// waits seconds rather than the minute the framework defaults to. Default five seconds.
    /// </summary>
    public TimeSpan IdempotencyInFlightLease { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Binds the <c>Conformance</c> section and rejects a value the host cannot run with.</summary>
    /// <exception cref="InvalidOperationException">A setting is missing or out of range.</exception>
    public static ConformanceSettings Read(IConfiguration configuration)
    {
        var settings = configuration.GetSection("Conformance").Get<ConformanceSettings>() ?? new ConformanceSettings();

        if (!Uri.TryCreate(settings.AllowedOrigin, UriKind.Absolute, out _))
        {
            throw new InvalidOperationException(
                "Conformance:AllowedOrigin must be an absolute origin such as http://localhost:5173."
            );
        }

        if (string.IsNullOrWhiteSpace(settings.UserName) || string.IsNullOrWhiteSpace(settings.Password))
        {
            throw new InvalidOperationException("Conformance:UserName and Conformance:Password must not be empty.");
        }

        if (
            settings.AccessTokenLifetime < TimeSpan.FromSeconds(1)
            || settings.RefreshTokenLifetime <= settings.AccessTokenLifetime
        )
        {
            throw new InvalidOperationException(
                "Conformance:AccessTokenLifetime must be at least one second and shorter than Conformance:RefreshTokenLifetime."
            );
        }

        return settings;
    }
}
