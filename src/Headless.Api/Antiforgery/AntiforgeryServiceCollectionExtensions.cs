// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Cryptography;
using Headless.Checks;
using Headless.Http;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Headless.Api;

public static class AntiforgeryServiceCollectionExtensions
{
    /// <summary>
    /// Registers ASP.NET Core antiforgery with Headless-standard defaults: the <c>X-XSRF-TOKEN</c>
    /// header name, an <c>HttpOnly</c> cookie with <c>Lax</c> same-site and request-matched secure
    /// policy, and an application-discriminator-derived cookie name so multi-app deployments on the
    /// same host do not collide.
    /// </summary>
    /// <param name="services">The service collection to register into.</param>
    /// <returns>The same service collection.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> is <see langword="null"/>.</exception>
    public static IServiceCollection AddHeadlessAntiforgery(this IServiceCollection services)
    {
        Argument.IsNotNull(services);

        // Insert ahead of ASP.NET Core's AntiforgeryOptionsSetup so the Headless cookie name wins even when
        // AddAntiforgery/AddControllersWithViews/AddRazorPages was registered first, while still letting any explicit
        // user Configure<AntiforgeryOptions> override it afterwards.
        var alreadyRegistered = false;

        for (var i = 0; i < services.Count; i++)
        {
            var descriptor = services[i];

            if (
                descriptor.ServiceType == typeof(IConfigureOptions<AntiforgeryOptions>)
                && descriptor.ImplementationType == typeof(AntiforgeryOptionsConfiguration)
            )
            {
                alreadyRegistered = true;
                break;
            }
        }

        if (!alreadyRegistered)
        {
            services.Insert(
                0,
                ServiceDescriptor.Transient<IConfigureOptions<AntiforgeryOptions>, AntiforgeryOptionsConfiguration>()
            );
        }

        services.AddAntiforgery(options =>
        {
            options.HeaderName = HttpHeaderNames.Antiforgery;
            options.Cookie.HttpOnly = true;
            options.Cookie.SameSite = SameSiteMode.Lax;
            options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        });

        return services;
    }

    private sealed class AntiforgeryOptionsConfiguration(IOptions<DataProtectionOptions> optionsAccessor)
        : IConfigureOptions<AntiforgeryOptions>
    {
        private readonly DataProtectionOptions _dataProtectionOptions = optionsAccessor.Value;

        public void Configure(AntiforgeryOptions options)
        {
            Argument.IsNotNull(options);

            if (options.Cookie.Name is null)
            {
                var applicationId = _dataProtectionOptions.ApplicationDiscriminator ?? string.Empty;
                options.Cookie.Name = HttpHeaderNames.Antiforgery + "_" + _ComputeCookieName(applicationId);
            }
        }

        private static string _ComputeCookieName(string applicationId)
        {
            var fullHash = SHA256.HashData(Encoding.UTF8.GetBytes(applicationId));

            return Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlEncode(fullHash, 0, 8);
        }
    }
}
