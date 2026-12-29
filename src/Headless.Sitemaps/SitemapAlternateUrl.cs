// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Xml;
using Headless.Checks;

namespace Headless.Sitemaps;

/// <summary>Represents a localized alternate URL node within a sitemap URL.</summary>
public sealed record SitemapAlternateUrl
{
    /// <summary>Gets the alternate URL location.</summary>
    /// <exception cref="ArgumentNullException">The value is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">The value is not an absolute URI.</exception>
    public required Uri Location
    {
        get;
        init
        {
            Argument.IsNotNull(value);
            Argument.IsTrue(value.IsAbsoluteUri, SitemapConstants.AbsoluteLocationRequired, nameof(value));
            field = value;
        }
    }

    /// <summary>
    /// Gets the language code in ISO 639-1 format, with an optional region code in ISO 3166-1 Alpha 2
    /// format, such as <c>ar-eg</c>.
    /// </summary>
    /// <remarks>
    /// ISO 639-1: https://en.wikipedia.org/wiki/List_of_ISO_639-1_codes
    /// ISO 3166-1 Alpha 2: https://en.wikipedia.org/wiki/ISO_3166-1_alpha-2
    /// </remarks>
    /// <exception cref="ArgumentException">The value is <see langword="null"/>, whitespace, or contains invalid XML characters.</exception>
    public required string LanguageCode
    {
        get;
        init
        {
            Argument.IsNotNullOrWhiteSpace(value);

            try
            {
                XmlConvert.VerifyXmlChars(value);
            }
            catch (XmlException e)
            {
                throw new ArgumentException("Language code contains invalid XML characters.", nameof(value), e);
            }

            field = value;
        }
    }
}
