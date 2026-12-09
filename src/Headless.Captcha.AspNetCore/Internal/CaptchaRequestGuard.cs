// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Captcha.Resources;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Captcha.Internal;

/// <summary>The CAPTCHA check both the Minimal API wrapper and the MVC resource filter run.</summary>
internal static class CaptchaRequestGuard
{
    // A private key, so nothing outside this assembly can mark a request verified.
    private static readonly object _ResultsKey = new();

    /// <summary>
    /// Checks the request against every requirement that applies to the endpoint. Returns <see langword="null"/> when
    /// the request may proceed, or the rejection to write.
    /// </summary>
    /// <remarks>
    /// Each verifier sees the token at most once per request, because tokens are single-use: a route group and its
    /// endpoint, a controller and its action, or a <c>MapControllers()</c> convention and an attribute all reuse the
    /// first result and only add their own action check.
    /// </remarks>
    /// <exception cref="InvalidOperationException">No verifier is registered for a requirement's provider.</exception>
    public static async ValueTask<CaptchaRejection?> CheckAsync(
        HttpContext context,
        IReadOnlyList<RequireCaptchaAttribute> requirements
    )
    {
        if (requirements.Count == 0)
        {
            return null;
        }

        var services = context.RequestServices;
        var options = services.GetRequiredService<IOptions<CaptchaAspNetCoreOptions>>().Value;

        // Resolved before reading the token and outside the try below: a missing registration is a deployment defect
        // that must fail the request, never turn into a 503 that looks like a provider outage.
        var verifiers = new ICaptchaVerifier[requirements.Count];

        for (var i = 0; i < requirements.Count; i++)
        {
            var providerName = requirements[i].ProviderName ?? options.DefaultProviderName;
            verifiers[i] = providerName is null
                ? services.GetRequiredService<ICaptchaVerifier>()
                : services.GetRequiredService<ICaptchaProvider>().GetVerifier(providerName);
        }

        var results = _GetResults(context);
        CaptchaToken? token = null;

        for (var i = 0; i < requirements.Count; i++)
        {
            var verifier = verifiers[i];

            if (!results.TryGetValue(verifier, out var result))
            {
                token ??= await CaptchaTokenExtractor.ExtractAsync(context.Request, options).ConfigureAwait(false);

                var rejection = _Verify(token.Value, options);

                if (rejection is not null)
                {
                    return rejection;
                }

                try
                {
                    var request = new CaptchaVerifyRequest
                    {
                        Response = token.Value.Value!,
                        RemoteIp = _GetRemoteIp(context),
                    };

                    result = await verifier.VerifyAsync(request, context.RequestAborted).ConfigureAwait(false);
                }
#pragma warning disable CA1031 // Any verifier failure means the token could not be checked; the request fails closed with 503.
                catch (Exception e) when (!context.RequestAborted.IsCancellationRequested)
#pragma warning restore CA1031
                {
                    services
                        .GetRequiredService<ILoggerFactory>()
                        .CreateLogger(typeof(CaptchaRequestGuard).FullName!)
                        .LogCaptchaVerifierFailure(e);

                    return new(StatusCodes.Status503ServiceUnavailable, CaptchaMessageDescriber.CaptchaUnavailable());
                }

                results[verifier] = result;
            }

            if (!result.Success)
            {
                return new(StatusCodes.Status400BadRequest, CaptchaMessageDescriber.InvalidCaptcha());
            }

            var expectedAction = requirements[i].ExpectedAction;

            if (expectedAction is not null && !string.Equals(result.Action, expectedAction, StringComparison.Ordinal))
            {
                return new(StatusCodes.Status400BadRequest, CaptchaMessageDescriber.InvalidCaptcha());
            }
        }

        return null;
    }

    private static CaptchaRejection? _Verify(CaptchaToken token, CaptchaAspNetCoreOptions options)
    {
        return token.Status switch
        {
            CaptchaTokenStatus.Missing => new(
                StatusCodes.Status400BadRequest,
                CaptchaMessageDescriber.CaptchaRequired()
            ),
            CaptchaTokenStatus.Unreadable => new(
                StatusCodes.Status400BadRequest,
                CaptchaMessageDescriber.InvalidCaptcha()
            ),
            // A token past the limit is not a token any provider issued; refusing it here keeps it off the wire.
            _ when token.Value!.Length > options.MaxTokenLength => new(
                StatusCodes.Status400BadRequest,
                CaptchaMessageDescriber.InvalidCaptcha()
            ),
            _ => null,
        };
    }

    private static Dictionary<ICaptchaVerifier, CaptchaVerifyResult> _GetResults(HttpContext context)
    {
        if (context.Items.TryGetValue(_ResultsKey, out var value))
        {
            return (Dictionary<ICaptchaVerifier, CaptchaVerifyResult>)value!;
        }

        var results = new Dictionary<ICaptchaVerifier, CaptchaVerifyResult>(ReferenceEqualityComparer.Instance);
        context.Items[_ResultsKey] = results;

        return results;
    }

    private static string? _GetRemoteIp(HttpContext context)
    {
        var address = context.Connection.RemoteIpAddress;

        if (address is null)
        {
            return null;
        }

        // A dual-stack socket reports an IPv4 client as ::ffff:a.b.c.d, which providers do not match against the
        // address the widget saw.
        return (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).ToString();
    }
}
