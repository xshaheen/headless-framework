// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;

namespace Headless.FluentValidation.Resources;

/// <summary>
/// Compile-time constants for the <c>errors[].code</c> values emitted by the Headless FluentValidation
/// extension rules (see <see cref="FluentValidatorErrorDescriber"/>). All codes follow the framework-standard
/// <c>g:snake_case</c> shape (the <c>g:</c> prefix marks the shared "general" descriptor space). Clients should
/// branch on these constants rather than inspect the human-readable description, which is localized.
/// </summary>
[PublicAPI]
public static class FluentValidatorErrorCodes
{
    // Geographic coordinates

    /// <summary>An invalid longitude value.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string InvalidLongitude = "g:invalid_longitude";

    /// <summary>An invalid latitude value.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string InvalidLatitude = "g:invalid_latitude";

    // Strings

    /// <summary>A string that must contain only digits.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string OnlyNumbers = "g:only_numbers";

    /// <summary>A string that must contain only a decimal number.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string OnlyDecimals = "g:only_decimals";

    /// <summary>An invalid URL slug.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string InvalidSlug = "g:invalid_slug";

    /// <summary>An invalid username.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string InvalidUsername = "g:invalid_username";

    /// <summary>An invalid postal/ZIP code.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string InvalidZipCode = "g:invalid_zip_code";

    /// <summary>An invalid hex color.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string InvalidHexColor = "g:invalid_hex_color";

    /// <summary>An invalid Base64 string.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string InvalidBase64 = "g:invalid_base64";

    /// <summary>A string with leading or trailing whitespace.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string NotTrimmed = "g:not_trimmed";

    /// <summary>An invalid culture/locale name.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string InvalidCulture = "g:invalid_culture";

    /// <summary>A string that contains a <c>&lt;script&gt;</c> element.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string ContainsScripts = "g:contains_scripts";

    // Network

    /// <summary>An invalid IPv4 address.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string InvalidIpv4 = "g:invalid_ipv4";

    /// <summary>An invalid IPv6 address.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string InvalidIpv6 = "g:invalid_ipv6";

    /// <summary>An invalid IP address.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string InvalidIp = "g:invalid_ip";

    // Enums

    /// <summary>A string that is not a defined enum member name.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string InvalidEnumName = "g:invalid_enum_name";

    // Relative date/time

    /// <summary>A value that must be in the past.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string MustBeInPast = "g:must_be_in_past";

    /// <summary>A value that must be in the future.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string MustBeInFuture = "g:must_be_in_future";

    /// <summary>A value that must not be in the past.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string MustNotBeInPast = "g:must_not_be_in_past";

    /// <summary>A value that must not be in the future.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string MustNotBeInFuture = "g:must_not_be_in_future";

    /// <summary>A date that does not meet the minimum age requirement.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string MinimumAge = "g:minimum_age";

    // Collections

    /// <summary>A collection that exceeds the maximum element count.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string MaximumElements = "g:maximum_elements";

    /// <summary>A collection that is below the minimum element count.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string MinimumElements = "g:minimum_elements";

    /// <summary>A collection that contains duplicate elements.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string UniqueElements = "g:unique_elements";

    // Phone numbers

    /// <summary>An invalid phone number.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string InvalidPhoneNumber = "g:invalid_phone_number";

    /// <summary>A missing or invalid country code.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string InvalidCountryCode = "g:invalid_country_code";

    /// <summary>A local-only phone number that is not valid internationally.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string LocalPhoneNumber = "g:local_phone_number";

    /// <summary>A number that is not a valid mobile phone number.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string InvalidMobileNumber = "g:invalid_mobile_number";

    // National IDs

    /// <summary>An invalid Egyptian national ID.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string InvalidEgyptianNationalId = "g:invalid_egyptian_national_id";

    // URLs and CORS origins

    /// <summary>An invalid URL.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string InvalidUrl = "g:invalid_url";

    /// <summary>A malformed CORS origin.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string InvalidOriginFormat = "g:invalid_origin_format";

    /// <summary>A CORS origin whose scheme is not <c>http</c> or <c>https</c>.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string InvalidOriginScheme = "g:invalid_origin_scheme";

    /// <summary>A CORS origin that includes a path, query, or fragment.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string InvalidOriginPath = "g:invalid_origin_path";

    /// <summary>A CORS origin that ends with a trailing slash.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string InvalidOriginTrailingSlash = "g:invalid_origin_trailing_slash";

    // Files

    /// <summary>A file that has zero bytes.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string FileNotEmpty = "g:file_not_empty";

    /// <summary>A file whose size is below the required minimum.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string FileGreaterThanOrEqualTo = "g:file_greater_than_or_equal_to";

    /// <summary>A file whose size exceeds the allowed maximum.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string FileLessThanOrEqualTo = "g:file_less_than_or_equal_to";

    /// <summary>A file whose declared content type is not in the accepted list.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string FileUnexpectedContentType = "g:file_unexpected_content_type";

    /// <summary>A file whose binary signature does not match an accepted format.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string FileUnexpectedSignature = "g:file_unexpected_signature";

    // FluentValidation built-in validators, mapped by HeadlessFluentValidationErrorCodeMapper

    /// <summary>An invalid email address.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string InvalidEmail = "g:invalid_email";

    /// <summary>An invalid credit card number.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string InvalidCreditCard = "g:invalid_credit_card";

    /// <summary>A value below the inclusive lower bound.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string GreaterThanOrEqual = "g:greater_than_or_equal";

    /// <summary>A value at or below the exclusive lower bound.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string GreaterThan = "g:greater_than";

    /// <summary>A value above the inclusive upper bound.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string LessThanOrEqual = "g:less_than_or_equal";

    /// <summary>A value at or above the exclusive upper bound.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string LessThan = "g:less_than";

    /// <summary>A string shorter than the minimum length.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string MinimumLength = "g:minimum_length";

    /// <summary>A string longer than the maximum length.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string MaximumLength = "g:maximum_length";

    /// <summary>A string whose length is outside the allowed range.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string InvalidLength = "g:invalid_length";

    /// <summary>A string whose length is not the exact required length.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string ExactLength = "g:exact_length";

    /// <summary>A value outside the inclusive range.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string InclusiveBetween = "g:inclusive_between";

    /// <summary>A value outside the exclusive range.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string ExclusiveBetween = "g:exclusive_between";

    /// <summary>A decimal with more digits or decimal places than allowed.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string InvalidScalePrecision = "g:invalid_scale_precision";

    /// <summary>A value that must be empty.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string MustBeEmpty = "g:must_be_empty";

    /// <summary>A value that must not be empty.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string MustBeNotEmpty = "g:must_be_not_empty";

    /// <summary>A value that must be null.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string MustBeNull = "g:must_be_null";

    /// <summary>A value that must not be null.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string MustBeNotNull = "g:must_be_not_null";

    /// <summary>A value that must equal the expected value.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string MustEqual = "g:must_equal";

    /// <summary>A value that must not equal the given value.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string MustNotEqual = "g:must_not_equal";

    /// <summary>A value that is not a defined enum member.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string EnumOutOfRange = "g:enum_out_of_range";

    /// <summary>A string that does not match the required pattern.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string InvalidPattern = "g:invalid_pattern";

    /// <summary>A value that failed a custom predicate rule.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string InvalidCondition = "g:invalid_condition";
}
