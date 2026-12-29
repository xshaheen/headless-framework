// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.FluentValidation;
using Headless.PhoneNumbers;
using Headless.Primitives;
using PhoneNumbers;
using DataAnnotationsPhoneAttribute = System.ComponentModel.DataAnnotations.PhoneAttribute;

namespace FluentValidation;

/// <summary>FluentValidation extension rules for phone number and country code properties.</summary>
public static class HeadlessPhoneNumberValidators
{
    private static readonly DataAnnotationsPhoneAttribute _PhoneAttribute = new();
    private static readonly PhoneNumberUtil _PhoneNumberUtil = PhoneNumberUtil.GetInstance();

    /// <summary>
    /// Validates that the nullable phone country code, when present, is greater than zero.
    /// </summary>
    /// <returns>The rule builder options for chaining.</returns>
    public static IRuleBuilderOptions<T, int?> PhoneCountryCode<T>(this IRuleBuilder<T, int?> builder)
    {
        return builder.GreaterThan(0).WithError(() => FluentValidatorErrors.InvalidCountryCode());
    }

    /// <summary>Validates that the phone country code is greater than zero.</summary>
    /// <returns>The rule builder options for chaining.</returns>
    public static IRuleBuilderOptions<T, int> PhoneCountryCode<T>(this IRuleBuilder<T, int> builder)
    {
        return builder.GreaterThan(0).WithError(() => FluentValidatorErrors.InvalidCountryCode());
    }

    private static void _AddPhoneFailure<TObj>(ValidationContext<TObj> context, string number, ValidationError error)
    {
        // Custom failures bypass FluentValidation's MessageFormatter, so substitute the placeholder here
        // rather than leaving a literal "{PropertyValue}" token in the rendered message.
        var message = error.Message.Replace("{PropertyValue}", number, StringComparison.Ordinal);

        // The number stays out of the params: a 422 never echoes the caller's submitted value.
        context.AddFailure((error with { Message = message }).ToValidationFailure(context.PropertyPath, number));
    }

    private static void _ValidateParsedNumber<TObj>(
        ValidationContext<TObj> context,
        string rawInput,
        string attemptedValue,
        string? defaultRegion = null,
        int? expectedCountryCode = null
    )
    {
        PhoneNumbers.PhoneNumber maybePhoneNumber;

        try
        {
            maybePhoneNumber = _PhoneNumberUtil.Parse(rawInput, defaultRegion);
        }
        catch (NumberParseException e)
        {
            // INVALID_COUNTRY_CODE has its own code; every other parse error (incl. any future/unknown
            // ErrorType) degrades to "invalid number" rather than throwing and turning input into a 500.
            var error =
                e.ErrorType == ErrorType.INVALID_COUNTRY_CODE
                    ? FluentValidatorErrors.InvalidCountryCode()
                    : FluentValidatorErrors.InvalidPhoneNumber();

            _AddPhoneFailure(context, attemptedValue, error);

            return;
        }

        if (expectedCountryCode.HasValue && maybePhoneNumber.CountryCode != expectedCountryCode.Value)
        {
            _AddPhoneFailure(context, attemptedValue, FluentValidatorErrors.InvalidCountryCode());

            return;
        }

        switch (_PhoneNumberUtil.IsPossibleNumberWithReason(maybePhoneNumber))
        {
            case PhoneNumberUtil.ValidationResult.IS_POSSIBLE:
                return;
            case PhoneNumberUtil.ValidationResult.IS_POSSIBLE_LOCAL_ONLY:
                _AddPhoneFailure(context, attemptedValue, FluentValidatorErrors.LocalPhoneNumber());

                return;
            case PhoneNumberUtil.ValidationResult.INVALID_COUNTRY_CODE:
                _AddPhoneFailure(context, attemptedValue, FluentValidatorErrors.InvalidCountryCode());

                return;
            case PhoneNumberUtil.ValidationResult.TOO_SHORT:
            case PhoneNumberUtil.ValidationResult.INVALID_LENGTH:
            case PhoneNumberUtil.ValidationResult.TOO_LONG:
            default:
                // Known short/long/length failures and any future/unknown result degrade to "invalid number".
                _AddPhoneFailure(context, attemptedValue, FluentValidatorErrors.InvalidPhoneNumber());

                return;
        }
    }

#nullable disable // keep the builder nullability-agnostic: binds to nullable and non-nullable properties, preserving the caller's nullability
    extension<T>(IRuleBuilder<T, string> builder)
    {
        /// <summary>
        /// Validates the phone number using the .NET <c>PhoneAttribute</c> heuristic (basic format
        /// check only; does not verify the number against a country code).
        /// Passes <see langword="null"/> and whitespace-only values through without failure.
        /// </summary>
        /// <returns>The rule builder options for chaining.</returns>
        public IRuleBuilderOptions<T, string> BasicPhoneNumber()
        {
            return builder
                .Must(value => string.IsNullOrWhiteSpace(value) || _PhoneAttribute.IsValid(value))
                .WithError(() => FluentValidatorErrors.InvalidPhoneNumber());
        }

        /// <summary>
        /// Validates a local phone number combined with a country code resolved at validation time
        /// via <paramref name="countryCodeFunc"/>. The country code is resolved to its region and parsed by
        /// libphonenumber, requiring the parsed calling code to match <paramref name="countryCodeFunc"/>.
        /// Passes <see langword="null"/> and whitespace-only values through without failure.
        /// </summary>
        /// <param name="countryCodeFunc">A function that extracts the numeric country code (e.g. 20 for Egypt) from the root object.</param>
        /// <returns>The rule builder options for chaining.</returns>
        public IRuleBuilderOptionsConditions<T, string> PhoneNumber(Func<T, int> countryCodeFunc)
        {
            return builder.Custom(
                (number, context) =>
                {
                    if (string.IsNullOrWhiteSpace(number))
                    {
                        return;
                    }

                    var countryCode = countryCodeFunc(context.InstanceToValidate);

                    if (countryCode <= 0)
                    {
                        _AddPhoneFailure(context, number, FluentValidatorErrors.InvalidCountryCode());

                        return;
                    }

                    var region = _PhoneNumberUtil.GetRegionCodeForCountryCode(countryCode);

                    if (string.Equals(region, "ZZ", StringComparison.Ordinal))
                    {
                        _AddPhoneFailure(context, number, FluentValidatorErrors.InvalidCountryCode());

                        return;
                    }

                    // Non-geographic calling codes ("001", e.g. +800) require an explicit '+' prefix to parse.
                    if (
                        string.Equals(region, "001", StringComparison.Ordinal)
                        && !number.TrimStart().StartsWith('+', StringComparison.Ordinal)
                    )
                    {
                        _ValidateParsedNumber(
                            context,
                            "+" + countryCode.ToString(CultureInfo.InvariantCulture) + number,
                            number,
                            defaultRegion: null,
                            expectedCountryCode: countryCode
                        );

                        return;
                    }

                    _ValidateParsedNumber(
                        context,
                        number,
                        number,
                        defaultRegion: region,
                        expectedCountryCode: countryCode
                    );
                }
            );
        }

        /// <summary>
        /// Validates an E.164-style international phone number (must include country code prefix,
        /// e.g. <c>+201234567890</c>). Parsed by libphonenumber.
        /// Passes <see langword="null"/> and whitespace-only values through without failure.
        /// </summary>
        /// <returns>The rule builder options for chaining.</returns>
        public IRuleBuilderOptionsConditions<T, string> InternationalPhoneNumber()
        {
            return builder.Custom(
                (phoneNumber, context) =>
                {
                    if (string.IsNullOrWhiteSpace(phoneNumber))
                    {
                        return;
                    }

                    _ValidateParsedNumber(context, phoneNumber, phoneNumber);
                }
            );
        }

        /// <summary>
        /// Validates a local number is a possible <b>mobile</b> number for the country code resolved at
        /// validation time via <paramref name="countryCodeFunc"/> (for example 20 for Egypt). Unlike
        /// <see cref="PhoneNumber"/>, this rejects landline / fixed-line numbers.
        /// Passes <see langword="null"/> and whitespace-only values through without failure.
        /// </summary>
        /// <param name="countryCodeFunc">A function that extracts the numeric country code from the root object.</param>
        /// <returns>The rule builder options for chaining.</returns>
        public IRuleBuilderOptionsConditions<T, string> MobilePhoneNumber(Func<T, int> countryCodeFunc)
        {
            return builder.Custom(
                (number, context) =>
                {
                    if (string.IsNullOrWhiteSpace(number))
                    {
                        return;
                    }

                    var countryCode = countryCodeFunc(context.InstanceToValidate);

                    if (!MobilePhoneNumberValidator.IsValid(number, countryCode))
                    {
                        _AddPhoneFailure(context, number, FluentValidatorErrors.InvalidMobileNumber());
                    }
                }
            );
        }

        /// <summary>
        /// Validates a local number is a possible <b>mobile</b> number for the ISO 3166-1 alpha-2 region
        /// code resolved at validation time via <paramref name="regionCodeFunc"/> (for example
        /// <c>"EG"</c>). Unlike <see cref="PhoneNumber"/>, this rejects landline / fixed-line numbers.
        /// Passes <see langword="null"/> and whitespace-only values through without failure.
        /// </summary>
        /// <param name="regionCodeFunc">A function that extracts the region code from the root object.</param>
        /// <returns>The rule builder options for chaining.</returns>
        public IRuleBuilderOptionsConditions<T, string> MobilePhoneNumber(Func<T, string> regionCodeFunc)
        {
            return builder.Custom(
                (number, context) =>
                {
                    if (string.IsNullOrWhiteSpace(number))
                    {
                        return;
                    }

                    var regionCode = regionCodeFunc(context.InstanceToValidate);

                    if (!MobilePhoneNumberValidator.IsValid(number, regionCode))
                    {
                        _AddPhoneFailure(context, number, FluentValidatorErrors.InvalidMobileNumber());
                    }
                }
            );
        }

        /// <summary>
        /// Validates an E.164-style international number (must start with <c>+</c>) is a possible
        /// <b>mobile</b> number. Unlike <see cref="InternationalPhoneNumber"/>, this rejects landline /
        /// fixed-line numbers. Passes <see langword="null"/> and whitespace-only values through without failure.
        /// </summary>
        /// <returns>The rule builder options for chaining.</returns>
        public IRuleBuilderOptionsConditions<T, string> InternationalMobileNumber()
        {
            return builder.Custom(
                (number, context) =>
                {
                    if (string.IsNullOrWhiteSpace(number))
                    {
                        return;
                    }

                    // The out-overload throws when the value does not start with '+', so guard first to
                    // keep malformed input a validation failure rather than an unhandled 500.
                    if (
                        !number.StartsWith('+', StringComparison.Ordinal)
                        || !MobilePhoneNumberValidator.IsValid(number, out _)
                    )
                    {
                        _AddPhoneFailure(context, number, FluentValidatorErrors.InvalidMobileNumber());
                    }
                }
            );
        }
    }
}
