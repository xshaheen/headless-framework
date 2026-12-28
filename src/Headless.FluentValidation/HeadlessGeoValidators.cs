// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.FluentValidation;
using Headless.Validators;

namespace FluentValidation;

/// <summary>FluentValidation extension rules for geographic coordinate values.</summary>
public static class HeadlessGeoValidators
{
    private const NumberStyles _CoordinateNumberStyles = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint;

    /// <summary>Validates that the value is a valid latitude in the range [-90, 90].</summary>
    /// <returns>The rule builder options for chaining.</returns>
    public static IRuleBuilderOptions<T, double> Latitude<T>(this IRuleBuilder<T, double> builder)
    {
        return builder
            .Must(GeoCoordinateValidator.IsValidLatitude)
            .WithErrorDescriptor(() => FluentValidatorErrors.InvalidLatitude());
    }

    /// <summary>Validates that the value is a valid latitude in the range [-90, 90]. Passes <see langword="null"/> through without failure.</summary>
    /// <returns>The rule builder options for chaining.</returns>
    public static IRuleBuilderOptions<T, double?> Latitude<T>(this IRuleBuilder<T, double?> builder)
    {
        return builder
            .Must(latitude => latitude is null || GeoCoordinateValidator.IsValidLatitude(latitude.Value))
            .WithErrorDescriptor(() => FluentValidatorErrors.InvalidLatitude());
    }

    /// <summary>Validates that the value is a valid longitude in the range [-180, 180].</summary>
    /// <returns>The rule builder options for chaining.</returns>
    public static IRuleBuilderOptions<T, double> Longitude<T>(this IRuleBuilder<T, double> builder)
    {
        return builder
            .Must(GeoCoordinateValidator.IsValidLongitude)
            .WithErrorDescriptor(() => FluentValidatorErrors.InvalidLongitude());
    }

    /// <summary>Validates that the value is a valid longitude in the range [-180, 180]. Passes <see langword="null"/> through without failure.</summary>
    /// <returns>The rule builder options for chaining.</returns>
    public static IRuleBuilderOptions<T, double?> Longitude<T>(this IRuleBuilder<T, double?> builder)
    {
        return builder
            .Must(longitude => longitude is null || GeoCoordinateValidator.IsValidLongitude(longitude.Value))
            .WithErrorDescriptor(() => FluentValidatorErrors.InvalidLongitude());
    }

#nullable disable // keep the builder nullability-agnostic: binds to nullable and non-nullable properties, preserving the caller's nullability
    /// <summary>
    /// Validates that the string value, when parsed as a decimal number, represents a valid latitude
    /// in the range [-90, 90]. Passes <see langword="null"/> through without failure.
    /// </summary>
    /// <returns>The rule builder options for chaining.</returns>
    public static IRuleBuilderOptions<T, string> Latitude<T>(this IRuleBuilder<T, string> builder)
#nullable restore
    {
        return builder
            .Must(latitude =>
                latitude is null
                || (
                    double.TryParse(latitude, _CoordinateNumberStyles, CultureInfo.InvariantCulture, out var lat)
                    && GeoCoordinateValidator.IsValidLatitude(lat)
                )
            )
            .WithErrorDescriptor(() => FluentValidatorErrors.InvalidLatitude());
    }

#nullable disable // keep the builder nullability-agnostic: binds to nullable and non-nullable properties, preserving the caller's nullability
    /// <summary>
    /// Validates that the string value, when parsed as a decimal number, represents a valid longitude
    /// in the range [-180, 180]. Passes <see langword="null"/> through without failure.
    /// </summary>
    /// <returns>The rule builder options for chaining.</returns>
    public static IRuleBuilderOptions<T, string> Longitude<T>(this IRuleBuilder<T, string> builder)
#nullable restore
    {
        return builder
            .Must(longitude =>
                longitude is null
                || (
                    double.TryParse(longitude, _CoordinateNumberStyles, CultureInfo.InvariantCulture, out var lon)
                    && GeoCoordinateValidator.IsValidLongitude(lon)
                )
            )
            .WithErrorDescriptor(() => FluentValidatorErrors.InvalidLongitude());
    }
}
