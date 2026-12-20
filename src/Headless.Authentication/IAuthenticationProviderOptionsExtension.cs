// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.Extensions.DependencyInjection;

namespace Headless.Authentication;

/// <summary>
/// Extension point implemented by storage providers and optional integration packages to register their services into
/// <c>AddHeadlessAuthentication</c>.
/// </summary>
[PublicAPI]
public interface IAuthenticationProviderOptionsExtension
{
    /// <summary>Adds the provider or capability services to <paramref name="services"/>.</summary>
    void AddServices(IServiceCollection services);
}
