// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.FluentValidation;

namespace FluentValidation;

/// <summary>
/// Maps FluentValidation built-in error codes to the framework's <c>g:snake_case</c> error code shape.
/// </summary>
public static class HeadlessFluentValidationErrorCodeMapper
{
    /// <summary>
    /// Maps a FluentValidation built-in error code (for example <c>"EmailValidator"</c>) to the
    /// equivalent Headless error code (for example <c>"g:invalid_email"</c>).
    /// </summary>
    /// <param name="errorCode">The FluentValidation error code to map, or <see langword="null"/>.</param>
    /// <returns>
    /// The mapped Headless error code when a known mapping exists; the original
    /// <paramref name="errorCode"/> when no mapping is defined; or <see langword="null"/> when
    /// <paramref name="errorCode"/> is <see langword="null"/>.
    /// </returns>
    [return: NotNullIfNotNull(nameof(errorCode))]
    public static string? MapToHeadlessErrorCode(string? errorCode)
    {
        return errorCode switch
        {
            null => null,
            "EmailValidator" => FluentValidatorErrorCodes.InvalidEmail,
            "CreditCardValidator" => FluentValidatorErrorCodes.InvalidCreditCard,
            "GreaterThanOrEqualValidator" => FluentValidatorErrorCodes.GreaterThanOrEqual,
            "GreaterThanValidator" => FluentValidatorErrorCodes.GreaterThan,
            "LessThanOrEqualValidator" => FluentValidatorErrorCodes.LessThanOrEqual,
            "LessThanValidator" => FluentValidatorErrorCodes.LessThan,
            "MinimumLengthValidator" => FluentValidatorErrorCodes.MinimumLength,
            "MaximumLengthValidator" => FluentValidatorErrorCodes.MaximumLength,
            "LengthValidator" => FluentValidatorErrorCodes.InvalidLength,
            "ExactLengthValidator" => FluentValidatorErrorCodes.ExactLength,
            "InclusiveBetweenValidator" => FluentValidatorErrorCodes.InclusiveBetween,
            "ExclusiveBetweenValidator" => FluentValidatorErrorCodes.ExclusiveBetween,
            "ScalePrecisionValidator" => FluentValidatorErrorCodes.InvalidScalePrecision,
            "EmptyValidator" => FluentValidatorErrorCodes.MustBeEmpty,
            "NotEmptyValidator" => FluentValidatorErrorCodes.MustBeNotEmpty,
            "NullValidator" => FluentValidatorErrorCodes.MustBeNull,
            "NotNullValidator" => FluentValidatorErrorCodes.MustBeNotNull,
            "EqualValidator" => FluentValidatorErrorCodes.MustEqual,
            "NotEqualValidator" => FluentValidatorErrorCodes.MustNotEqual,
            "EnumValidator" or "StringEnumValidator" => FluentValidatorErrorCodes.EnumOutOfRange,
            "RegularExpressionValidator" => FluentValidatorErrorCodes.InvalidPattern,
            "PredicateValidator" or "AsyncPredicateValidator" => FluentValidatorErrorCodes.InvalidCondition,
            _ => errorCode,
        };
    }
}
