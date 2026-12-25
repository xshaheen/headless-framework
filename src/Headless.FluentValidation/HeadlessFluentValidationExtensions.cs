// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation.Results;
using Headless.Checks;
using Headless.Primitives;

namespace FluentValidation;

/// <summary>FluentValidation integration helpers for the Headless error descriptor model.</summary>
[PublicAPI]
public static class HeadlessFluentValidationExtensions
{
    /// <summary>
    /// Applies an <see cref="ErrorDescriptor"/> to the rule, setting the error code, error message,
    /// and severity in a single call.
    /// </summary>
    /// <remarks>
    /// The factory is called again for every failure, so a description read from a localized resource follows the
    /// culture of the request being validated. Validators are commonly registered as singletons and built once, so
    /// a description captured at construction would answer every later request in the language of the first. The
    /// code and severity are read once, when the rule is built, and must not depend on the culture.
    /// </remarks>
    /// <typeparam name="T">The type being validated.</typeparam>
    /// <typeparam name="TProperty">The property type being validated.</typeparam>
    /// <param name="rule">The rule builder options to configure.</param>
    /// <param name="errorDescriptorFactory">
    /// Creates the descriptor whose code, description, and severity are applied to the rule, for example a describer
    /// method group such as <c>FluentValidatorErrors.InvalidSlug</c>.
    /// </param>
    /// <returns>The same rule builder options for chaining.</returns>
    public static IRuleBuilderOptions<T, TProperty> WithErrorDescriptor<T, TProperty>(
        this IRuleBuilderOptions<T, TProperty> rule,
        Func<ErrorDescriptor> errorDescriptorFactory
    )
    {
        Argument.IsNotNull(errorDescriptorFactory);

        var errorDescriptor = errorDescriptorFactory();

        return rule.WithErrorCode(errorDescriptor.Code)
            .WithMessage(_ => _Describe(errorDescriptorFactory()))
            .WithSeverity(errorDescriptor.Severity.ToSeverity());
    }

    /// <summary>
    /// Creates a <see cref="ValidationFailure"/> from an <see cref="ErrorDescriptor"/>, carrying its code, description,
    /// severity, and params.
    /// </summary>
    /// <remarks>
    /// Use it where a rule adds a failure by hand, such as <c>context.AddFailure(...)</c> inside <c>Custom</c>. A failure
    /// built with <c>new ValidationFailure(...)</c> has no params, so the error loses them on its way to the response.
    /// The params go in <see cref="ValidationFailure.FormattedMessagePlaceholderValues"/>, which
    /// <see cref="ToErrorDescriptors"/> reads back, keeping only the scalar values. A descriptor without params produces a failure whose
    /// <see cref="ValidationFailure.FormattedMessagePlaceholderValues"/> is <see langword="null"/>.
    /// <para>
    /// The description becomes the failure's message as it is: no FluentValidation message formatting runs on a failure
    /// added by hand. Format a templated description, such as a <see cref="Headless.FluentValidation.FluentValidatorErrors"/> text with a
    /// <c>{PropertyValue}</c> placeholder, before you call this method, or attach that descriptor to a rule with
    /// <see cref="WithErrorDescriptor{T,TProperty}"/> instead.
    /// </para>
    /// </remarks>
    /// <param name="errorDescriptor">The descriptor to convert.</param>
    /// <param name="propertyName">
    /// The property path the failure belongs to, for example <c>context.PropertyPath</c> inside a <c>Custom</c> rule.
    /// </param>
    /// <param name="attemptedValue">The value that failed validation, or <see langword="null"/> when there is none.</param>
    /// <returns>A new failure with the descriptor's code, description, severity, and params.</returns>
    public static ValidationFailure ToValidationFailure(
        this ErrorDescriptor errorDescriptor,
        string propertyName,
        object? attemptedValue = null
    )
    {
        Argument.IsNotNull(errorDescriptor);
        Argument.IsNotNull(propertyName);

        return new ValidationFailure(propertyName, _Describe(errorDescriptor), attemptedValue)
        {
            ErrorCode = errorDescriptor.Code,
            Severity = errorDescriptor.Severity.ToSeverity(),
            // FluentValidation annotates the placeholder values as non-null, but its own formatter stores null values
            // there too, so a null param value is a valid entry and the forgiving operator only bridges the annotation.
            FormattedMessagePlaceholderValues = errorDescriptor.Params is { Count: > 0 } descriptorParams
                ? new Dictionary<string, object>(descriptorParams!, StringComparer.OrdinalIgnoreCase)
                : null,
        };
    }

    private static string _Describe(ErrorDescriptor errorDescriptor)
    {
        return string.IsNullOrWhiteSpace(errorDescriptor.Description)
            ? errorDescriptor.Code
            : errorDescriptor.Description;
    }

    /// <summary>Converts a FluentValidation <see cref="ValidationSeverity"/> to the Headless <see cref="Severity"/> equivalent.</summary>
    /// <param name="severity">The FluentValidation severity to convert.</param>
    /// <returns>The corresponding <see cref="Severity"/> value.</returns>
    public static Severity ToSeverity(this ValidationSeverity severity)
    {
        return severity switch
        {
            ValidationSeverity.Information => Severity.Info,
            ValidationSeverity.Warning => Severity.Warning,
            ValidationSeverity.Error => Severity.Error,
            > ValidationSeverity.Error => Severity.Error,
            < ValidationSeverity.Information => Severity.Info,
        };
    }

    /// <summary>
    /// Groups <see cref="ValidationFailure"/> instances by camelCase property path and converts each into an
    /// <see cref="ErrorDescriptor"/>, mapping FluentValidation built-in codes via
    /// <see cref="HeadlessFluentValidationErrorCodeMapper.MapToHeadlessErrorCode"/>.
    /// </summary>
    /// <remarks>
    /// Each descriptor's params keep only scalar placeholder values: strings, characters, booleans, numbers, dates and
    /// times, GUIDs, enums, and <see langword="null"/>. <c>PropertyValue</c>, the value the caller submitted, is always
    /// left out, so a 422 response never echoes the request's data. A non-scalar value, such as a nested object or a
    /// collection, is left out too. The description was already formatted from every placeholder value.
    /// </remarks>
    /// <param name="failures">The validation failures to convert.</param>
    /// <returns>
    /// A dictionary keyed by camelCase property path, with each value being the list of
    /// <see cref="ErrorDescriptor"/> instances for that property.
    /// </returns>
    public static IReadOnlyDictionary<string, IReadOnlyList<ErrorDescriptor>> ToErrorDescriptors(
        this IEnumerable<ValidationFailure> failures
    )
    {
        return failures
            .GroupBy(
                // Two rules can spell one property differently (a nameof and a camelCase literal), and both name the same
                // field in the response, so the key is made camelCase before it groups.
                failure => failure.PropertyName.CamelizePropertyPath(),
                failure =>
                {
                    var paramsDictionary = _ToResponseParams(failure.FormattedMessagePlaceholderValues);
                    string errorCode;

                    if (string.IsNullOrWhiteSpace(failure.ErrorCode))
                    {
                        errorCode = failure.ErrorMessage;
                    }
                    else
                    {
                        errorCode = HeadlessFluentValidationErrorCodeMapper.MapToHeadlessErrorCode(failure.ErrorCode);

                        // Normalize the fluent validation property path
                        if (
                            // Is fluent validation error code
                            !string.Equals(errorCode, failure.ErrorCode, StringComparison.Ordinal)
                            && paramsDictionary is { Count: > 0 }
                            && paramsDictionary.TryGetValue("PropertyPath", out var value)
                            && value is string propertyPath
                        )
                        {
                            paramsDictionary["PropertyPath"] = propertyPath.CamelizePropertyPath();
                        }
                    }

                    var severity = _ToValidationSeverity(failure.Severity);

                    // No params survive when the failure was constructed manually (no message formatting ran) or every
                    // placeholder value was dropped, so fall back to the parameterless-descriptor constructor.
                    return paramsDictionary is null
                        ? new ErrorDescriptor(code: errorCode, description: failure.ErrorMessage, severity: severity)
                        : new ErrorDescriptor(
                            code: errorCode,
                            description: failure.ErrorMessage,
                            paramsDictionary: paramsDictionary,
                            severity: severity
                        );
                },
                StringComparer.Ordinal
            )
            .ToDictionary(
                failureGroup => failureGroup.Key,
                IReadOnlyList<ErrorDescriptor> (failureGroup) => failureGroup.ToList(),
                StringComparer.Ordinal
            );
    }

    // The params go out in the 422 body. PropertyValue is the value the caller submitted, so echoing it leaks personal
    // data into every log and tracker that stores problem details, and for a nested object it is the object itself,
    // whose serialization can throw and drop the whole errors body. A non-scalar value from any other placeholder has
    // the same serialization risk. The message was already formatted from these values, so dropping them loses
    // nothing a client reads.
    private static Dictionary<string, object?>? _ToResponseParams(Dictionary<string, object>? placeholderValues)
    {
        if (placeholderValues is null)
        {
            return null;
        }

        var responseParams = new Dictionary<string, object?>(placeholderValues.Count, StringComparer.OrdinalIgnoreCase);

        foreach (var (key, value) in placeholderValues)
        {
            if (!string.Equals(key, "PropertyValue", StringComparison.OrdinalIgnoreCase) && _IsScalar(value))
            {
                responseParams[key] = value;
            }
        }

        return responseParams.Count > 0 ? responseParams : null;
    }

    private static bool _IsScalar(object? value)
    {
        return value
            is null
                or string
                or char
                or bool
                or sbyte
                or byte
                or short
                or ushort
                or int
                or uint
                or long
                or ulong
                or float
                or double
                or decimal
                or DateTime
                or DateTimeOffset
                or DateOnly
                or TimeOnly
                or TimeSpan
                or Guid
                or Enum;
    }

    private static ValidationSeverity _ToValidationSeverity(Severity severity)
    {
        return severity switch
        {
            Severity.Info => ValidationSeverity.Information,
            Severity.Warning => ValidationSeverity.Warning,
            _ => ValidationSeverity.Error,
        };
    }
}
