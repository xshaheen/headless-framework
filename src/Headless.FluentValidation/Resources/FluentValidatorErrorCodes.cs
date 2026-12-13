// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.FluentValidation;
using Headless.Primitives;

[assembly: ResourceCatalog(typeof(FluentValidatorErrorCodesCatalog))]

namespace Headless.FluentValidation;

/// <summary>
/// Codes the framework assigns to FluentValidation's built-in validators through
/// <see cref="global::FluentValidation.HeadlessFluentValidationErrorCodeMapper"/>. FluentValidation localizes their messages itself, so they
/// have no catalog entry. The Headless extension rules' codes are in <see cref="FluentValidatorErrors.Codes"/>. Branch on
/// these constants rather than the localized description.
/// </summary>
[PublicAPI]
public static class FluentValidatorErrorCodes
{
    /// <summary>An invalid email address.</summary>
    public const string InvalidEmail = "g:invalid_email";

    /// <summary>An invalid credit card number.</summary>
    public const string InvalidCreditCard = "g:invalid_credit_card";

    /// <summary>A value below the inclusive lower bound.</summary>
    public const string GreaterThanOrEqual = "g:greater_than_or_equal";

    /// <summary>A value at or below the exclusive lower bound.</summary>
    public const string GreaterThan = "g:greater_than";

    /// <summary>A value above the inclusive upper bound.</summary>
    public const string LessThanOrEqual = "g:less_than_or_equal";

    /// <summary>A value at or above the exclusive upper bound.</summary>
    public const string LessThan = "g:less_than";

    /// <summary>A string shorter than the minimum length.</summary>
    public const string MinimumLength = "g:minimum_length";

    /// <summary>A string longer than the maximum length.</summary>
    public const string MaximumLength = "g:maximum_length";

    /// <summary>A string whose length is outside the allowed range.</summary>
    public const string InvalidLength = "g:invalid_length";

    /// <summary>A string whose length is not the exact required length.</summary>
    public const string ExactLength = "g:exact_length";

    /// <summary>A value outside the inclusive range.</summary>
    public const string InclusiveBetween = "g:inclusive_between";

    /// <summary>A value outside the exclusive range.</summary>
    public const string ExclusiveBetween = "g:exclusive_between";

    /// <summary>A decimal with more digits or decimal places than allowed.</summary>
    public const string InvalidScalePrecision = "g:invalid_scale_precision";

    /// <summary>A value that must be empty.</summary>
    public const string MustBeEmpty = "g:must_be_empty";

    /// <summary>A value that must not be empty.</summary>
    public const string MustBeNotEmpty = "g:must_be_not_empty";

    /// <summary>A value that must be null.</summary>
    public const string MustBeNull = "g:must_be_null";

    /// <summary>A value that must not be null.</summary>
    public const string MustBeNotNull = "g:must_be_not_null";

    /// <summary>A value that must equal the expected value.</summary>
    public const string MustEqual = "g:must_equal";

    /// <summary>A value that must not equal the given value.</summary>
    public const string MustNotEqual = "g:must_not_equal";

    /// <summary>A value that is not a defined enum member.</summary>
    public const string EnumOutOfRange = "g:enum_out_of_range";

    /// <summary>A string that does not match the required pattern.</summary>
    public const string InvalidPattern = "g:invalid_pattern";

    /// <summary>A value that failed a custom predicate rule.</summary>
    public const string InvalidCondition = "g:invalid_condition";
}

internal sealed class FluentValidatorErrorCodesCatalog : IResourceCatalog
{
    private const string _Package = "Headless.FluentValidation";
    private const string _TypeName = "Headless.FluentValidation.FluentValidatorErrorCodes";
    private const string _Group = nameof(FluentValidatorErrorCodes);

    public IReadOnlyList<ResourceCatalogEntry> Entries { get; } =
    [
        new(
            FluentValidatorErrorCodes.InvalidEmail,
            ResourceCatalogKind.Error,
            _Package,
            _TypeName,
            nameof(FluentValidatorErrorCodes.InvalidEmail),
            _Group
        ),
        new(
            FluentValidatorErrorCodes.InvalidCreditCard,
            ResourceCatalogKind.Error,
            _Package,
            _TypeName,
            nameof(FluentValidatorErrorCodes.InvalidCreditCard),
            _Group
        ),
        new(
            FluentValidatorErrorCodes.GreaterThanOrEqual,
            ResourceCatalogKind.Error,
            _Package,
            _TypeName,
            nameof(FluentValidatorErrorCodes.GreaterThanOrEqual),
            _Group
        ),
        new(
            FluentValidatorErrorCodes.GreaterThan,
            ResourceCatalogKind.Error,
            _Package,
            _TypeName,
            nameof(FluentValidatorErrorCodes.GreaterThan),
            _Group
        ),
        new(
            FluentValidatorErrorCodes.LessThanOrEqual,
            ResourceCatalogKind.Error,
            _Package,
            _TypeName,
            nameof(FluentValidatorErrorCodes.LessThanOrEqual),
            _Group
        ),
        new(
            FluentValidatorErrorCodes.LessThan,
            ResourceCatalogKind.Error,
            _Package,
            _TypeName,
            nameof(FluentValidatorErrorCodes.LessThan),
            _Group
        ),
        new(
            FluentValidatorErrorCodes.MinimumLength,
            ResourceCatalogKind.Error,
            _Package,
            _TypeName,
            nameof(FluentValidatorErrorCodes.MinimumLength),
            _Group
        ),
        new(
            FluentValidatorErrorCodes.MaximumLength,
            ResourceCatalogKind.Error,
            _Package,
            _TypeName,
            nameof(FluentValidatorErrorCodes.MaximumLength),
            _Group
        ),
        new(
            FluentValidatorErrorCodes.InvalidLength,
            ResourceCatalogKind.Error,
            _Package,
            _TypeName,
            nameof(FluentValidatorErrorCodes.InvalidLength),
            _Group
        ),
        new(
            FluentValidatorErrorCodes.ExactLength,
            ResourceCatalogKind.Error,
            _Package,
            _TypeName,
            nameof(FluentValidatorErrorCodes.ExactLength),
            _Group
        ),
        new(
            FluentValidatorErrorCodes.InclusiveBetween,
            ResourceCatalogKind.Error,
            _Package,
            _TypeName,
            nameof(FluentValidatorErrorCodes.InclusiveBetween),
            _Group
        ),
        new(
            FluentValidatorErrorCodes.ExclusiveBetween,
            ResourceCatalogKind.Error,
            _Package,
            _TypeName,
            nameof(FluentValidatorErrorCodes.ExclusiveBetween),
            _Group
        ),
        new(
            FluentValidatorErrorCodes.InvalidScalePrecision,
            ResourceCatalogKind.Error,
            _Package,
            _TypeName,
            nameof(FluentValidatorErrorCodes.InvalidScalePrecision),
            _Group
        ),
        new(
            FluentValidatorErrorCodes.MustBeEmpty,
            ResourceCatalogKind.Error,
            _Package,
            _TypeName,
            nameof(FluentValidatorErrorCodes.MustBeEmpty),
            _Group
        ),
        new(
            FluentValidatorErrorCodes.MustBeNotEmpty,
            ResourceCatalogKind.Error,
            _Package,
            _TypeName,
            nameof(FluentValidatorErrorCodes.MustBeNotEmpty),
            _Group
        ),
        new(
            FluentValidatorErrorCodes.MustBeNull,
            ResourceCatalogKind.Error,
            _Package,
            _TypeName,
            nameof(FluentValidatorErrorCodes.MustBeNull),
            _Group
        ),
        new(
            FluentValidatorErrorCodes.MustBeNotNull,
            ResourceCatalogKind.Error,
            _Package,
            _TypeName,
            nameof(FluentValidatorErrorCodes.MustBeNotNull),
            _Group
        ),
        new(
            FluentValidatorErrorCodes.MustEqual,
            ResourceCatalogKind.Error,
            _Package,
            _TypeName,
            nameof(FluentValidatorErrorCodes.MustEqual),
            _Group
        ),
        new(
            FluentValidatorErrorCodes.MustNotEqual,
            ResourceCatalogKind.Error,
            _Package,
            _TypeName,
            nameof(FluentValidatorErrorCodes.MustNotEqual),
            _Group
        ),
        new(
            FluentValidatorErrorCodes.EnumOutOfRange,
            ResourceCatalogKind.Error,
            _Package,
            _TypeName,
            nameof(FluentValidatorErrorCodes.EnumOutOfRange),
            _Group
        ),
        new(
            FluentValidatorErrorCodes.InvalidPattern,
            ResourceCatalogKind.Error,
            _Package,
            _TypeName,
            nameof(FluentValidatorErrorCodes.InvalidPattern),
            _Group
        ),
        new(
            FluentValidatorErrorCodes.InvalidCondition,
            ResourceCatalogKind.Error,
            _Package,
            _TypeName,
            nameof(FluentValidatorErrorCodes.InvalidCondition),
            _Group
        ),
    ];
}
