// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers;
using Headless.FluentValidation;
using Headless.Primitives;

namespace FluentValidation;

/// <summary>FluentValidation extension rules for URL and CORS origin string properties.</summary>
public static class HeadlessUrlValidators
{
    private static readonly SearchValues<char> _AuthorityDelimiters = SearchValues.Create(['/', '\\', '?', '#']);
#nullable disable // keep the builder nullability-agnostic: binds to nullable and non-nullable properties, preserving the caller's nullability
    extension<T>(IRuleBuilder<T, string> rule)
    {
        /// <summary>
        /// Validates that the value is any absolute URI. Accepts every scheme, including
        /// <c>javascript:</c> and <c>data:</c>; use <c>HttpUrl</c> or <c>HttpsOnlyUrl</c>
        /// for any URL that will be rendered in markup or dereferenced.
        /// </summary>
        public IRuleBuilderOptions<T, string> Url()
        {
            return rule.Must(maybeUrl => maybeUrl is null || Uri.TryCreate(maybeUrl, UriKind.Absolute, out _))
                .WithErrorDescriptor(() => FluentValidatorErrors.InvalidUrl());
        }

        /// <summary>
        /// Validates that the value is an absolute <c>http://</c> or <c>https://</c> URL.
        /// Passes <see langword="null"/> through without failure.
        /// </summary>
        /// <returns>The rule builder options for chaining.</returns>
        public IRuleBuilderOptions<T, string> HttpUrl()
        {
            return _SchemeUrl(rule, scheme =>
                string.Equals(scheme, Uri.UriSchemeHttp, StringComparison.Ordinal)
                || string.Equals(scheme, Uri.UriSchemeHttps, StringComparison.Ordinal)
            );
        }

        /// <summary>
        /// Validates that the value is an absolute <c>https://</c> URL.
        /// Passes <see langword="null"/> through without failure.
        /// </summary>
        /// <returns>The rule builder options for chaining.</returns>
        public IRuleBuilderOptions<T, string> HttpsOnlyUrl()
        {
            return _SchemeUrl(rule, scheme => string.Equals(scheme, Uri.UriSchemeHttps, StringComparison.Ordinal));
        }

        /// <summary>
        /// Validates that the value is an absolute <c>https://</c> URL, or an <c>http://</c> URL whose host is
        /// loopback. User information is rejected for both schemes. Passes <see langword="null"/> through without
        /// failure.
        /// </summary>
        /// <remarks>
        /// Use this rule for credential-bearing remote endpoints that must support local development or test servers.
        /// </remarks>
        /// <returns>The rule builder options for chaining.</returns>
        public IRuleBuilderOptions<T, string> HttpsOrLoopbackHttpUrl()
        {
            return rule.Must(maybeUrl =>
                    maybeUrl is null
                    || (
                        Uri.TryCreate(maybeUrl, UriKind.Absolute, out var uri)
                        && string.IsNullOrEmpty(uri.UserInfo)
                        && !_HasRawUserInfo(maybeUrl)
                        && (
                            string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal)
                            || (
                                string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.Ordinal) && uri.IsLoopback
                            )
                        )
                    )
                )
                .WithErrorDescriptor(() => FluentValidatorErrors.InvalidUrl());
        }

        /// <summary>
        /// Validates that the value is an absolute <c>file://</c> URL.
        /// Passes <see langword="null"/> through without failure.
        /// </summary>
        /// <returns>The rule builder options for chaining.</returns>
        public IRuleBuilderOptions<T, string> FileUrl()
        {
            return _SchemeUrl(rule, scheme => string.Equals(scheme, Uri.UriSchemeFile, StringComparison.Ordinal));
        }

        /// <summary>
        /// Validates that the value is an absolute <c>ftp://</c> URL.
        /// Passes <see langword="null"/> through without failure.
        /// </summary>
        /// <returns>The rule builder options for chaining.</returns>
        public IRuleBuilderOptions<T, string> FtpUrl()
        {
            return _SchemeUrl(rule, scheme => string.Equals(scheme, Uri.UriSchemeFtp, StringComparison.Ordinal));
        }

        /// <summary>
        /// Validates that the value is an absolute <c>mailto:</c> URL.
        /// Passes <see langword="null"/> through without failure.
        /// </summary>
        /// <returns>The rule builder options for chaining.</returns>
        public IRuleBuilderOptions<T, string> MailtoUrl()
        {
            return _SchemeUrl(rule, scheme => string.Equals(scheme, Uri.UriSchemeMailto, StringComparison.Ordinal));
        }

        /// <summary>
        /// Validates that the value is a well-formed CORS origin: an absolute
        /// <c>http://</c> or <c>https://</c> URI with no path, query, fragment, or trailing slash
        /// (for example <c>https://example.com</c> or <c>https://example.com:8080</c>), or the
        /// wildcard <c>*</c>. Passes <see langword="null"/> through without failure.
        /// </summary>
        /// <remarks>
        /// Surrounding whitespace causes a format failure — trimmed values are never valid Origin
        /// headers and the raw string must match exactly.
        /// </remarks>
        /// <returns>The rule builder options for chaining.</returns>
        public IRuleBuilderOptionsConditions<T, string> CorsOrigin()
        {
            return rule.Custom(
                (maybeOrigin, context) =>
                {
                    if (maybeOrigin is null)
                    {
                        return;
                    }

                    // Surrounding whitespace parses (Uri.TryCreate trims) but never matches a real Origin header.
                    if (maybeOrigin.AsSpan().Trim().Length != maybeOrigin.Length)
                    {
                        _BuildOriginFailure(context, maybeOrigin, FluentValidatorErrors.InvalidOriginFormat());

                        return;
                    }

                    if (string.Equals(maybeOrigin, "*", StringComparison.Ordinal))
                    {
                        return;
                    }

                    if (!Uri.TryCreate(maybeOrigin, UriKind.Absolute, out var uri))
                    {
                        _BuildOriginFailure(context, maybeOrigin, FluentValidatorErrors.InvalidOriginFormat());

                        return;
                    }

                    if (
                        !string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.Ordinal)
                        && !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal)
                    )
                    {
                        _BuildOriginFailure(
                            context,
                            maybeOrigin,
                            FluentValidatorErrors.InvalidOriginScheme(),
                            uri.Scheme
                        );

                        return;
                    }

                    var separatorIndex = maybeOrigin.IndexOf("://", StringComparison.Ordinal);

                    if (separatorIndex < 0)
                    {
                        _BuildOriginFailure(context, maybeOrigin, FluentValidatorErrors.InvalidOriginFormat());

                        return;
                    }

                    var afterScheme = maybeOrigin.AsSpan(separatorIndex + 3);
                    var delimiterIndex = afterScheme.IndexOfAny(_AuthorityDelimiters);
                    var authority = delimiterIndex >= 0 ? afterScheme[..delimiterIndex] : afterScheme;

                    // A serialized origin (RFC 6454) is scheme://host[:port] only; userinfo (including empty '@') is never part of it.
                    if (!string.IsNullOrEmpty(uri.UserInfo) || authority.Contains('@'))
                    {
                        _BuildOriginFailure(context, maybeOrigin, FluentValidatorErrors.InvalidOriginFormat());

                        return;
                    }

                    // Scan the raw string after '://': Uri normalizes dot-segments and backslashes into '/'.
                    if (delimiterIndex >= 0)
                    {
                        var remainder = afterScheme[delimiterIndex..];

                        if (remainder.SequenceEqual("/"))
                        {
                            _BuildOriginFailure(
                                context,
                                maybeOrigin,
                                FluentValidatorErrors.InvalidOriginTrailingSlash()
                            );
                        }
                        else
                        {
                            _BuildOriginFailure(context, maybeOrigin, FluentValidatorErrors.InvalidOriginPath());
                        }
                    }
                }
            );
        }
    }

#nullable restore

    private static bool _HasRawUserInfo(string value)
    {
        var separatorIndex = value.IndexOf("://", StringComparison.Ordinal);

        if (separatorIndex < 0)
        {
            return false;
        }

        var afterScheme = value.AsSpan(separatorIndex + 3);
        var delimiterIndex = afterScheme.IndexOfAny(_AuthorityDelimiters);
        var authority = delimiterIndex >= 0 ? afterScheme[..delimiterIndex] : afterScheme;

        return authority.Contains('@');
    }

    private static IRuleBuilderOptions<T, string?> _SchemeUrl<T>(
        IRuleBuilder<T, string?> rule,
        Func<string, bool> schemeMatches
    )
    {
        return rule.Must(maybeUrl =>
                maybeUrl is null
                || (Uri.TryCreate(maybeUrl, UriKind.Absolute, out var uri) && schemeMatches(uri.Scheme))
            )
            .WithErrorDescriptor(() => FluentValidatorErrors.InvalidUrl());
    }

    private static void _BuildOriginFailure<TObj>(
        ValidationContext<TObj> context,
        string origin,
        ErrorDescriptor descriptor,
        string? scheme = null
    )
    {
        var (code, description, severity) = descriptor;

        // Custom failures bypass FluentValidation's MessageFormatter, so substitute the placeholders here
        // rather than leaving literal "{PropertyValue}"/"{Scheme}" tokens in the rendered message.
        var message = description.Replace("{PropertyValue}", origin, StringComparison.Ordinal);

        // The scheme goes to the 422 as a param. The origin stays out: a 422 never echoes the caller's submitted value.
        var parameters = new Dictionary<string, object?>(
            descriptor.Params ?? new Dictionary<string, object?>(),
            StringComparer.OrdinalIgnoreCase
        );

        if (scheme is not null)
        {
            message = message.Replace("{Scheme}", scheme, StringComparison.Ordinal);
            parameters["Scheme"] = scheme;
        }

        context.AddFailure(
            new ErrorDescriptor(code, message, parameters, severity).ToValidationFailure(context.PropertyPath, origin)
        );
    }
}
