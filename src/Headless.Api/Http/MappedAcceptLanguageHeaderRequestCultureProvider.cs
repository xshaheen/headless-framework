// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Frozen;
using Headless.Checks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Localization;

namespace Headless.Api;

/// <summary>
/// Maps the primary language of each Accept-Language candidate to formatting and UI cultures.
/// Unmapped tags retain their full names and their place in the header provider's preference order.
/// </summary>
/// <param name="mappings">Primary language keys, matched without regard to case, such as <c>ar</c> for both <c>ar</c> and <c>ar-SA</c>.</param>
/// <exception cref="ArgumentNullException">The mappings or a target culture are null.</exception>
/// <exception cref="ArgumentException">Two keys differ only by case.</exception>
[PublicAPI]
public sealed class MappedAcceptLanguageHeaderRequestCultureProvider(
    IReadOnlyDictionary<string, RequestCulture> mappings
) : AcceptLanguageHeaderRequestCultureProvider
{
    private readonly FrozenDictionary<string, RequestCulture> _mappings = Argument
        .IsNotNull(mappings)
        .ToFrozenDictionary(pair => pair.Key, pair => Argument.IsNotNull(pair.Value), StringComparer.OrdinalIgnoreCase);

    /// <inheritdoc />
    public override async Task<ProviderCultureResult?> DetermineProviderCultureResult(HttpContext httpContext)
    {
        var result = await base.DetermineProviderCultureResult(httpContext).ConfigureAwait(false);
        if (result is null)
        {
            return null;
        }

        var lookup = _mappings.GetAlternateLookup<ReadOnlySpan<char>>();
        ProviderCultureResult? mapped = null;
        for (var i = 0; i < result.Cultures.Count; i++)
        {
            var tag = result.Cultures[i].AsSpan();
            var separator = tag.IndexOf('-');
            var language = separator < 0 ? tag : tag[..separator];
            if (!lookup.TryGetValue(language, out var target))
            {
                continue;
            }

            // The base provider shares one list between both cultures. Split it only on the first match.
            mapped ??= new ProviderCultureResult([.. result.Cultures], [.. result.UICultures]);
            mapped.Cultures[i] = target.Culture.Name;
            mapped.UICultures[i] = target.UICulture.Name;
        }

        return mapped ?? result;
    }
}
