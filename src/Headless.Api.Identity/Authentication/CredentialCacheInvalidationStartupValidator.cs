// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Api.Identity;

/// <summary>Fails startup when the invalidator cannot get its store, instead of on the first revocation.</summary>
internal sealed class CredentialCacheInvalidationStartupValidator(IServiceProvider provider) : IHeadlessStartupValidator
{
    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">No shared store is available to the invalidator.</exception>
    public Task ValidateAsync(CancellationToken cancellationToken)
    {
        // Resolve here rather than in the constructor, so the failure is reported with every other startup check.
        _ = provider.GetRequiredService<CredentialCacheInvalidator>();

        return Task.CompletedTask;
    }
}
