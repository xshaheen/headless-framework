// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Cloudflare;

/// <summary><see cref="ICloudflareCachePurgerProvider"/> over the keyed purgers of the named zones.</summary>
internal sealed class KeyedServiceCloudflareCachePurgerProvider(
    IServiceProvider serviceProvider,
    IReadOnlySet<string> registeredNames
) : ICloudflareCachePurgerProvider
{
    public IReadOnlySet<string> RegisteredNames { get; } = registeredNames;

    public ICloudflareCachePurger GetPurger(string name) =>
        GetPurgerOrNull(name)
        ?? throw new InvalidOperationException(
            $"No Cloudflare zone is configured under the name '{name}'. Add it first, for example "
                + $"setup.AddNamedZone(\"{name}\", o => {{ o.ZoneId = …; o.ApiToken = …; }})."
        );

    public ICloudflareCachePurger? GetPurgerOrNull(string name)
    {
        Argument.IsNotNullOrWhiteSpace(name);

        // The keyed services also hold consumer registrations; only a configured zone name resolves.
        return RegisteredNames.Contains(name) ? serviceProvider.GetKeyedService<ICloudflareCachePurger>(name) : null;
    }
}
