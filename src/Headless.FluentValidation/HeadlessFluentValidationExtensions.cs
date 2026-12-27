// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation.Results;
using Headless.Checks;
using Headless.Primitives;

namespace FluentValidation;

/// <summary>FluentValidation integration helpers for <see cref="ValidationError"/>.</summary>
[PublicAPI]
public static class HeadlessFluentValidationExtensions
{
    /// <summary>
    /// Sets the error the rule reports, which gives the failure its code, message, and params in a single call.
    /// </summary>
    /// <remarks>
    /// The factory is called again for every failure, so a message read from a localized resource follows the
    /// culture of the request being validated. Validators are commonly registered as singletons and built once, so
    /// a message captured at construction would answer every later request in the language of the first. The code is
    /// read once, when the rule is built, and must not depend on the culture.
    /// <para>
    /// The params join the rule's own placeholder values, such as <c>PropertyName</c> or <c>MaxLength</c>, and replace one
    /// of the same name. <see cref="ToValidationErrors"/> reads them all back, keeping only the scalar values. A
    /// <c>WithMessage</c> call after this one replaces the message and drops the error's params.
    /// </para>
    /// </remarks>
    /// <typeparam name="T">The type being validated.</typeparam>
    /// <typeparam name="TProperty">The property type being validated.</typeparam>
    /// <param name="rule">The rule builder options to configure.</param>
    /// <param name="error">
    /// Creates the error the rule reports, such as <c>() => OrderErrors.QuantityTooSmall(1)</c>. Only an entry the
    /// catalog files under <c>validation</c> fits.
    /// </param>
    /// <returns>The same rule builder options for chaining.</returns>
    public static IRuleBuilderOptions<T, TProperty> WithError<T, TProperty>(
        this IRuleBuilderOptions<T, TProperty> rule,
        Func<ValidationError> error
    )
    {
        Argument.IsNotNull(error);

        return rule.WithErrorCode(error().Code)
            .Configure(configured =>
                configured.Current.SetErrorMessage(
                    (context, _) =>
                    {
                        var broken = error();

                        // The failure takes its placeholder values from this formatter once the message is made. The context
                        // is null when a client-side adapter reads the message with no validation running.
                        if (context is not null && broken.Params is { } parameters)
                        {
                            foreach (var (name, value) in parameters)
                            {
                                context.MessageFormatter.AppendArgument(name, value);
                            }
                        }

                        return _Describe(broken);
                    }
                )
            );
    }

    /// <summary>
    /// Creates a <see cref="ValidationFailure"/> from a broken rule, carrying its code, message,
    /// and params.
    /// </summary>
    /// <remarks>
    /// Use it where a rule adds a failure by hand, such as <c>context.AddFailure(...)</c> inside <c>Custom</c>. A failure
    /// built with <c>new ValidationFailure(...)</c> has no params, so the error loses them on its way to the response.
    /// The params go in <see cref="ValidationFailure.FormattedMessagePlaceholderValues"/>, which
    /// <see cref="ToValidationErrors"/> reads back, keeping only the scalar values. An error without params produces a failure whose
    /// <see cref="ValidationFailure.FormattedMessagePlaceholderValues"/> is <see langword="null"/>.
    /// <para>
    /// The message goes on the failure as it is: no FluentValidation message formatting runs on a failure
    /// added by hand. Format a templated message, such as a <see cref="Headless.FluentValidation.FluentValidatorErrors"/> text with a
    /// <c>{PropertyValue}</c> placeholder, before you call this method, or attach that error to a rule with
    /// <see cref="WithError{T,TProperty}"/> instead.
    /// </para>
    /// </remarks>
    /// <param name="error">The broken rule to convert.</param>
    /// <param name="propertyName">
    /// The property path the failure belongs to, for example <c>context.PropertyPath</c> inside a <c>Custom</c> rule.
    /// </param>
    /// <param name="attemptedValue">The value that failed validation, or <see langword="null"/> when there is none.</param>
    /// <returns>A new failure with the error's code, message, and params.</returns>
    public static ValidationFailure ToValidationFailure(
        this ValidationError error,
        string propertyName,
        object? attemptedValue = null
    )
    {
        Argument.IsNotNull(error);
        Argument.IsNotNull(propertyName);

        return new ValidationFailure(propertyName, _Describe(error), attemptedValue)
        {
            ErrorCode = error.Code,
            // FluentValidation annotates the placeholder values as non-null, but its own formatter stores null values
            // there too, so a null param value is a valid entry and the forgiving operator only bridges the annotation.
            FormattedMessagePlaceholderValues = error.Params is { } parameters
                ? new Dictionary<string, object>(parameters!, StringComparer.OrdinalIgnoreCase)
                : null,
        };
    }

    private static string _Describe(ValidationError error)
    {
        return string.IsNullOrWhiteSpace(error.Message) ? error.Code : error.Message;
    }

    /// <summary>
    /// Groups <see cref="ValidationFailure"/> instances by camelCase property path and converts each into a
    /// <see cref="ValidationError"/>, mapping FluentValidation built-in codes via
    /// <see cref="HeadlessFluentValidationErrorCodeMapper.MapToHeadlessErrorCode"/>.
    /// </summary>
    /// <remarks>
    /// Each error's params keep only scalar placeholder values: strings, characters, booleans, numbers, dates and
    /// times, GUIDs, enums, and <see langword="null"/>. <c>PropertyValue</c>, the value the caller submitted, is always
    /// left out, so a 422 response never echoes the request's data. A non-scalar value, such as a nested object or a
    /// collection, is left out too. The message was already formatted from every placeholder value.
    /// </remarks>
    /// <param name="failures">The validation failures to convert.</param>
    /// <returns>
    /// A dictionary keyed by camelCase property path, with each value being the list of
    /// <see cref="ValidationError"/> rules that property breaks, ready for <c>Error.Validation(...)</c>.
    /// </returns>
    public static IReadOnlyDictionary<string, IReadOnlyList<ValidationError>> ToValidationErrors(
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
                    // A failure built by hand can lack a message.
                    var message = failure.ErrorMessage ?? CommonErrorCodes.ValidationFailed;
                    string errorCode;

                    if (string.IsNullOrWhiteSpace(failure.ErrorCode))
                    {
                        errorCode = message;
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

                    // Params is null when the failure was constructed manually (no message formatting ran) or every
                    // placeholder value was dropped.
                    return new ValidationError(errorCode, message) { Params = paramsDictionary };
                },
                StringComparer.Ordinal
            )
            .ToDictionary(
                failureGroup => failureGroup.Key,
                IReadOnlyList<ValidationError> (failureGroup) => failureGroup.ToList(),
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
}
