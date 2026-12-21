// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Frozen;
using Headless.Checks;
using Headless.Primitives;

namespace Headless.Context;

/// <summary>
/// Resolves a recipient's preferred <see cref="CultureInfo"/> from the application's store so user-targeted async
/// work (such as notifications) renders in the recipient's language rather than the publisher's.
/// </summary>
/// <remarks>
/// Return <see langword="null"/> when the recipient has no stored language preference so resolution falls through to
/// the ambient culture or host default. Use <see cref="PreferredLocaleCultureExtensions.ToCultureInfo"/> when your
/// store persists <see cref="PreferredLocale"/>.
/// </remarks>
[PublicAPI]
public interface IRecipientLocaleResolver
{
    /// <summary>Resolves the preferred culture for <paramref name="context"/>, or <see langword="null"/> when unset.</summary>
    /// <param name="context">The target recipient identity and tenant context.</param>
    /// <param name="cancellationToken">Token used to cancel the lookup.</param>
    /// <returns>The resolved <see cref="CultureInfo"/>, or <see langword="null"/> if the recipient has no preference.</returns>
    ValueTask<CultureInfo?> ResolveAsync(RecipientLocaleContext context, CancellationToken cancellationToken);
}

/// <summary>Input context describing the target recipient for <see cref="IRecipientLocaleResolver"/>.</summary>
[PublicAPI]
public sealed record RecipientLocaleContext
{
    /// <summary>Gets the tenant identifier, or <see langword="null"/> for host scope.</summary>
    public string? TenantId { get; init; }

    /// <summary>Gets the recipient kind (for example <c>user</c> or <c>contact</c>).</summary>
    public required string RecipientKind { get; init; }

    /// <summary>Gets the unique identifier of the recipient within <see cref="RecipientKind"/>.</summary>
    public required string RecipientId { get; init; }

    /// <summary>Gets optional application-specific metadata associated with the recipient.</summary>
    public IReadOnlyDictionary<string, string>? Metadata { get; init; }
}

/// <summary>Bridges <see cref="PreferredLocale"/> (<c>language-ISO3Country</c>) to a runtime <see cref="CultureInfo"/>.</summary>
[PublicAPI]
public static class PreferredLocaleCultureExtensions
{
    private static readonly Lazy<
        FrozenDictionary<(string Language, string Country), CultureInfo>
    > _ByLanguageAndCountry = new(_BuildCultureMap);

    extension(PreferredLocale locale)
    {
        /// <summary>
        /// Converts this <see cref="PreferredLocale"/> (2-letter ISO language + 3-letter ISO country) to the
        /// matching specific <see cref="CultureInfo"/> (for example <c>ar-EGY</c> to <c>ar-EG</c>), falling back to
        /// the neutral language culture (<c>ar</c>) when no specific culture matches, or <see langword="null"/> when
        /// neither can be resolved.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="locale"/> is <see langword="null"/>.</exception>
        public CultureInfo? ToCultureInfo()
        {
            Argument.IsNotNull(locale);

            if (
                !string.IsNullOrWhiteSpace(locale.Language)
                && !string.IsNullOrWhiteSpace(locale.Country)
                && _ByLanguageAndCountry.Value.TryGetValue(
                    (locale.Language.ToLowerInvariant(), locale.Country.ToUpperInvariant()),
                    out var specific
                )
            )
            {
                return specific;
            }

            if (!string.IsNullOrWhiteSpace(locale.Language) && CultureHelper.IsValidCultureCode(locale.Language))
            {
                return CultureInfo.GetCultureInfo(locale.Language);
            }

            return null;
        }
    }

    private static FrozenDictionary<(string Language, string Country), CultureInfo> _BuildCultureMap()
    {
        var map = new Dictionary<(string Language, string Country), CultureInfo>();

        foreach (var culture in CultureInfo.GetCultures(CultureTypes.SpecificCultures))
        {
            if (string.IsNullOrEmpty(culture.Name))
            {
                continue;
            }

            try
            {
                var region = new RegionInfo(culture.Name);
                var key = (
                    culture.TwoLetterISOLanguageName.ToLowerInvariant(),
                    region.ThreeLetterISORegionName.ToUpperInvariant()
                );
                map.TryAdd(key, culture);
            }
            catch (ArgumentException)
            {
                // Skip custom or unmapped cultures under globalization-invariant or minimal ICU datasets.
            }
        }

        return map.ToFrozenDictionary();
    }
}
