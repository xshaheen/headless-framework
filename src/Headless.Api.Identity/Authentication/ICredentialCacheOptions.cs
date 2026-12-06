// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Api.Identity;

/// <summary>The opt-in credential cache settings both Identity-backed schemes share.</summary>
internal interface ICredentialCacheOptions
{
    TimeSpan? CredentialCacheDuration { get; }

    int CredentialCacheMaxEntries { get; }
}

internal sealed class CredentialCacheOptionsValidator : AbstractValidator<ICredentialCacheOptions>
{
    public CredentialCacheOptionsValidator(IServiceProviderIsService services)
    {
        RuleFor(x => x.CredentialCacheDuration)
            .GreaterThanOrEqualTo(TimeSpan.Zero)
            .LessThanOrEqualTo(CredentialAuthenticationCache.MaxDuration)
            .When(x => x.CredentialCacheDuration.HasValue);
        RuleFor(x => x.CredentialCacheMaxEntries).GreaterThan(0);

        // A cache nothing can invalidate would serve revoked credentials until expiry, so refuse it at startup.
        RuleFor(x => x.CredentialCacheDuration)
            .Must(_ => services.IsService(typeof(CredentialCacheInvalidator)))
            .When(x => x.CredentialCacheDuration > TimeSpan.Zero)
            .WithMessage(
                "Credential caching needs AddCredentialCacheInvalidation. Register it, or set CredentialCacheDuration "
                    + "to null to turn the cache off."
            );
    }
}
