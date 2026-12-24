// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Cloudflare;

/// <summary>
/// Resolves the cache purgers of the named zones added through
/// <see cref="HeadlessCloudflareSetupBuilder.AddNamedZone(string, Action{CloudflareCachePurgerOptions})"/>.
/// </summary>
/// <remarks>The default zone of <c>UseCachePurge</c> resolves as an unkeyed <see cref="ICloudflareCachePurger"/>, not here.</remarks>
[PublicAPI]
public interface ICloudflareCachePurgerProvider
{
    /// <summary>Gets the names of the configured named zones.</summary>
    IReadOnlySet<string> RegisteredNames { get; }

    /// <summary>Gets the purger of the named zone <paramref name="name"/>.</summary>
    /// <param name="name">The zone name given to <c>AddNamedZone</c>.</param>
    /// <returns>The purger of that zone.</returns>
    /// <exception cref="InvalidOperationException">No zone is configured under <paramref name="name"/>.</exception>
    ICloudflareCachePurger GetPurger(string name);

    /// <summary>Gets the purger of the named zone <paramref name="name"/>, or <see langword="null"/> when none is configured.</summary>
    /// <param name="name">The zone name given to <c>AddNamedZone</c>.</param>
    /// <returns>The purger of that zone, or <see langword="null"/>.</returns>
    ICloudflareCachePurger? GetPurgerOrNull(string name);
}
