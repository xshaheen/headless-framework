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

    // FluentValidation adds these to the failure of every rule. The name is null for a rule on the whole object, and only
    // a rule inside a collection has an index. PropertyValue is missing because a response never carries it.
    private static readonly ResourceCatalogParam[] _RuleParams =
    [
        new("propertyName", ResourceCatalogParamType.String, IsNullable: true),
        new("propertyPath", ResourceCatalogParamType.String),
        new("collectionIndex", ResourceCatalogParamType.Int, IsNullable: true),
    ];

    // The compared value has the type of the validated property, so its type is not fixed for the code.
    private static readonly ResourceCatalogParam[] _ComparisonParams =
    [
        .. _RuleParams,
        new("comparisonValue", ResourceCatalogParamType.Any),
        new("comparisonProperty", ResourceCatalogParamType.String),
    ];

    private static readonly ResourceCatalogParam[] _RangeParams =
    [
        .. _RuleParams,
        new("from", ResourceCatalogParamType.Any),
        new("to", ResourceCatalogParamType.Any),
    ];

    private static readonly ResourceCatalogParam[] _LengthParams =
    [
        .. _RuleParams,
        new("minLength", ResourceCatalogParamType.Int),
        new("maxLength", ResourceCatalogParamType.Int),
        new("totalLength", ResourceCatalogParamType.Int),
    ];

    private static readonly ResourceCatalogParam[] _ScalePrecisionParams =
    [
        .. _RuleParams,
        new("expectedPrecision", ResourceCatalogParamType.Int),
        new("expectedScale", ResourceCatalogParamType.Int),
        new("digits", ResourceCatalogParamType.Int),
        new("actualScale", ResourceCatalogParamType.Int),
    ];

    private static readonly ResourceCatalogParam[] _PatternParams =
    [
        .. _RuleParams,
        new("regularExpression", ResourceCatalogParamType.String),
    ];

    public IReadOnlyList<ResourceCatalogEntry> Entries { get; } =
    [
        _Entry(FluentValidatorErrorCodes.InvalidEmail, nameof(FluentValidatorErrorCodes.InvalidEmail), _RuleParams),
        _Entry(
            FluentValidatorErrorCodes.InvalidCreditCard,
            nameof(FluentValidatorErrorCodes.InvalidCreditCard),
            _RuleParams
        ),
        _Entry(
            FluentValidatorErrorCodes.GreaterThanOrEqual,
            nameof(FluentValidatorErrorCodes.GreaterThanOrEqual),
            _ComparisonParams
        ),
        _Entry(FluentValidatorErrorCodes.GreaterThan, nameof(FluentValidatorErrorCodes.GreaterThan), _ComparisonParams),
        _Entry(
            FluentValidatorErrorCodes.LessThanOrEqual,
            nameof(FluentValidatorErrorCodes.LessThanOrEqual),
            _ComparisonParams
        ),
        _Entry(FluentValidatorErrorCodes.LessThan, nameof(FluentValidatorErrorCodes.LessThan), _ComparisonParams),
        _Entry(FluentValidatorErrorCodes.MinimumLength, nameof(FluentValidatorErrorCodes.MinimumLength), _LengthParams),
        _Entry(FluentValidatorErrorCodes.MaximumLength, nameof(FluentValidatorErrorCodes.MaximumLength), _LengthParams),
        _Entry(FluentValidatorErrorCodes.InvalidLength, nameof(FluentValidatorErrorCodes.InvalidLength), _LengthParams),
        _Entry(FluentValidatorErrorCodes.ExactLength, nameof(FluentValidatorErrorCodes.ExactLength), _LengthParams),
        _Entry(
            FluentValidatorErrorCodes.InclusiveBetween,
            nameof(FluentValidatorErrorCodes.InclusiveBetween),
            _RangeParams
        ),
        _Entry(
            FluentValidatorErrorCodes.ExclusiveBetween,
            nameof(FluentValidatorErrorCodes.ExclusiveBetween),
            _RangeParams
        ),
        _Entry(
            FluentValidatorErrorCodes.InvalidScalePrecision,
            nameof(FluentValidatorErrorCodes.InvalidScalePrecision),
            _ScalePrecisionParams
        ),
        _Entry(FluentValidatorErrorCodes.MustBeEmpty, nameof(FluentValidatorErrorCodes.MustBeEmpty), _RuleParams),
        _Entry(FluentValidatorErrorCodes.MustBeNotEmpty, nameof(FluentValidatorErrorCodes.MustBeNotEmpty), _RuleParams),
        _Entry(FluentValidatorErrorCodes.MustBeNull, nameof(FluentValidatorErrorCodes.MustBeNull), _RuleParams),
        _Entry(FluentValidatorErrorCodes.MustBeNotNull, nameof(FluentValidatorErrorCodes.MustBeNotNull), _RuleParams),
        _Entry(FluentValidatorErrorCodes.MustEqual, nameof(FluentValidatorErrorCodes.MustEqual), _ComparisonParams),
        _Entry(
            FluentValidatorErrorCodes.MustNotEqual,
            nameof(FluentValidatorErrorCodes.MustNotEqual),
            _ComparisonParams
        ),
        _Entry(FluentValidatorErrorCodes.EnumOutOfRange, nameof(FluentValidatorErrorCodes.EnumOutOfRange), _RuleParams),
        _Entry(
            FluentValidatorErrorCodes.InvalidPattern,
            nameof(FluentValidatorErrorCodes.InvalidPattern),
            _PatternParams
        ),
        _Entry(
            FluentValidatorErrorCodes.InvalidCondition,
            nameof(FluentValidatorErrorCodes.InvalidCondition),
            _RuleParams
        ),
    ];

    private static ResourceCatalogEntry _Entry(string code, string name, IReadOnlyList<ResourceCatalogParam> parameters)
    {
        return new(
            code,
            ResourceCatalogKind.Error,
            _Package,
            _TypeName,
            name,
            _Group,
            parameters,
            ErrorKind: ResourceCatalogErrorKind.Validation
        );
    }
}
