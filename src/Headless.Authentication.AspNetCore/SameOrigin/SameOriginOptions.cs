// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.Authentication.AspNetCore.Internal;
using Headless.Primitives;
using Headless.Validators;

namespace Headless.Authentication.AspNetCore;

#pragma warning disable MA0048 // Validator lives alongside its options class by repository convention.

/// <summary>
/// Configures the same-origin CSRF guard enforced by <see cref="RequireSameOriginAttribute"/> and
/// <c>RequireSameOrigin()</c> on endpoints that accept cookie-carried credentials (such as refresh or logout).
/// </summary>
/// <remarks>
/// Evaluates <c>Origin</c> and <c>Sec-Fetch-Site</c> and fails closed: requests lacking both headers, carrying repeated
/// headers, or reporting <c>cross-site</c>, <c>none</c>, or unknown fetch-site values are rejected with HTTP 403.
/// When running behind a reverse proxy, place forwarded-headers middleware ahead of routing so the request's scheme
/// and host match the public origin.
/// </remarks>
public sealed class SameOriginOptions
{
    /// <summary>
    /// Additional trusted <c>http</c> or <c>https</c> origins on the same site (e.g., <c>https://app.example.com</c>
    /// calling <c>https://api.example.com</c>). Must be bare serialized origins without paths, trailing slashes,
    /// queries, or default ports. Listed origins pass when <c>Sec-Fetch-Site</c> is <c>same-site</c> or absent;
    /// <c>cross-site</c> and <c>none</c> are always refused.
    /// </summary>
    public List<string> AllowedOrigins { get; set; } = [];

    /// <summary>
    /// Optional predicate evaluated for origins not in <see cref="AllowedOrigins"/> under the same <c>same-site</c>
    /// rule (for example, allowing loopback ports in development).
    /// </summary>
    public Func<string, bool>? IsOriginAllowed { get; set; }

    /// <summary>
    /// Optional custom request header (e.g., <c>X-Requested-With</c>) that must be present and non-whitespace on every
    /// guarded request, adding defense-in-depth for browsers without fetch metadata.
    /// </summary>
    public string? RequiredHeaderName { get; set; }

    /// <summary>
    /// Factory returning the <see cref="ErrorDescriptor"/> included in HTTP 403 ProblemDetails responses. Defaults to
    /// <see cref="AuthenticationErrors.CrossSiteRequest"/> (<c>auth:cross_site_request</c>).
    /// </summary>
    public Func<ErrorDescriptor> RejectionError { get; set; } = DefaultRejectionError;

    /// <summary>Default rejection descriptor (<c>auth:cross_site_request</c>).</summary>
    public static ErrorDescriptor DefaultRejectionError() => AuthenticationErrors.CrossSiteRequest();
}

internal sealed class SameOriginOptionsValidator : AbstractValidator<SameOriginOptions>
{
    public SameOriginOptionsValidator()
    {
        RuleForEach(x => x.AllowedOrigins).Custom(_ValidateOrigin);

        RuleFor(x => x.RequiredHeaderName)
            .Must(HttpTokenValidator.IsValid)
            .When(static x => x.RequiredHeaderName is not null)
            .WithMessage(
                static (_, name) =>
                    $"{nameof(SameOriginOptions.RequiredHeaderName)} '{name}' is not a valid HTTP token: only ASCII letters, digits, and !#$%&'*+-.^_`|~ are allowed."
            );
    }

    private static void _ValidateOrigin(string? origin, ValidationContext<SameOriginOptions> context)
    {
        if (string.IsNullOrWhiteSpace(origin))
        {
            context.AddFailure("An allowed origin must not be empty.");
            return;
        }

        var problem = HttpSyntax.DescribeOriginProblem(origin);

        if (problem is not null)
        {
            context.AddFailure($"Allowed origin '{origin}' {problem}");
            return;
        }

        if (
            !origin.StartsWith(Uri.UriSchemeHttps + "://", StringComparison.OrdinalIgnoreCase)
            && !origin.StartsWith(Uri.UriSchemeHttp + "://", StringComparison.OrdinalIgnoreCase)
        )
        {
            context.AddFailure($"Allowed origin '{origin}' must use the http or https scheme.");
        }
    }
}
