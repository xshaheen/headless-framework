// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Primitives;
using Microsoft.AspNetCore.Identity;

namespace Headless.Api.Identity;

/// <summary>
/// Extension methods for converting between <see cref="IdentityError"/>/<see cref="IdentityResult"/>
/// and the framework's <see cref="Error"/>/<see cref="Result"/> types.
/// </summary>
[PublicAPI]
public static class IdentityResultExtensions
{
    private const string _DefaultPasswordField = "password";
    private const string _DefaultCurrentPasswordField = "currentPassword";

    /// <summary>Converts an <see cref="Error"/> to an <see cref="IdentityError"/> that carries it.</summary>
    /// <param name="error">The error to convert, such as one a custom <c>IPasswordValidator</c> reports.</param>
    /// <returns>A <see cref="ParamsIdentityError"/> with the same code, message, params, and kind.</returns>
    public static ParamsIdentityError ToIdentityError(this Error error)
    {
        return new ParamsIdentityError(error);
    }

    /// <summary>Converts an <see cref="IdentityError"/> to an <see cref="Error"/>.</summary>
    /// <param name="error">The identity error to convert.</param>
    /// <returns>
    /// The error a <see cref="ParamsIdentityError"/> carries. For any other, a <see cref="ValidationError"/> when Identity
    /// reports the code for input the caller can correct, else a <see cref="ConflictError"/>.
    /// </returns>
    public static Error ToError(this IdentityError error)
    {
        Argument.IsNotNull(error);

        if (error is ParamsIdentityError carrier)
        {
            return carrier.Error;
        }

        // Identity requires neither, so an application's validator can leave one out.
        var unknown = GeneralErrors.UnknownError();
        var code = error.Code ?? unknown.Code;
        var message = error.Description ?? unknown.Message;

        return _GetInputField(code, _DefaultPasswordField, _DefaultCurrentPasswordField) is null
            ? new ConflictError(code, message)
            : new ValidationError(code, message);
    }

    /// <summary>
    /// Converts an <see cref="IdentityResult"/> to a <see cref="Result"/>: a <see cref="ValidationError"/> for input the
    /// caller can correct, else the first error Identity reported, usually a <see cref="ConflictError"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A new password that breaks the policy, or was used before, is reported under <paramref name="passwordField"/>, a
    /// wrong current password under <paramref name="currentPasswordField"/>, an invalid username under <c>userName</c>, an
    /// invalid email under <c>email</c>, and an invalid role name under <c>role</c>. A <see cref="ValidationError"/> your
    /// own validator reports has no known field, so it is under the empty name. Every other failure, such as a taken
    /// username or an invalid token, is answered with the first error alone. Identity checks a username before an email,
    /// so the same request always gets the same answer.
    /// </para>
    /// <para>
    /// When Identity reports both kinds, the result holds only the input failures: the caller corrects those first, and
    /// the next attempt reports the other one if it still applies. Codes are recognized from both
    /// <see cref="HeadlessIdentityErrorDescriber"/> and Identity's own <see cref="IdentityErrorDescriber"/>.
    /// </para>
    /// </remarks>
    /// <param name="result">The identity result to convert.</param>
    /// <param name="passwordField">
    /// The request field the password came from, when it is not <c>password</c>; for example <c>newPassword</c>.
    /// </param>
    /// <param name="currentPasswordField">
    /// The request field the current password came from, when it is not <c>currentPassword</c>.
    /// </param>
    /// <returns>
    /// <see cref="Result.Success"/> when <see cref="IdentityResult.Succeeded"/> is <see langword="true"/>; otherwise the
    /// failure, with the unknown error when Identity reports one without any error.
    /// </returns>
    /// <exception cref="ArgumentException">
    /// <paramref name="passwordField"/> or <paramref name="currentPasswordField"/> is empty or white space.
    /// </exception>
    public static Result ToResult(
        this IdentityResult result,
        string passwordField = _DefaultPasswordField,
        string currentPasswordField = _DefaultCurrentPasswordField
    )
    {
        Argument.IsNotNull(result);
        Argument.IsNotNullOrWhiteSpace(passwordField);
        Argument.IsNotNullOrWhiteSpace(currentPasswordField);

        if (result.Succeeded)
        {
            return Result.Success;
        }

        var errors = result.Errors.Select(ToError).ToList();
        var fields = errors
            .OfType<ValidationError>()
            .SelectMany(error =>
                error.Errors.Count > 0
                    // A validator that named the field itself reports a set.
                    ? error.Errors.SelectMany(field => field.Value.Select(rule => (Field: field.Key, Rule: rule)))
                    : [(Field: _GetInputField(error.Code, passwordField, currentPasswordField) ?? "", Rule: error)]
            )
            .GroupBy(failure => failure.Field, failure => failure.Rule, StringComparer.Ordinal)
            .ToDictionary(
                field => field.Key,
                IReadOnlyList<ValidationError> (field) => [.. field],
                StringComparer.Ordinal
            );

        if (fields.Count > 0)
        {
            return Error.Validation(fields);
        }

        // IdentityResult.Failed() with no argument is a failure that says nothing about its cause.
        return errors is [var first, ..] ? first : GeneralErrors.UnknownError();
    }

    // The request field that broke a rule on its own, or null for a failure that depends on what is stored.
    private static string? _GetInputField(string code, string passwordField, string currentPasswordField)
    {
        return code switch
        {
            IdentityErrors.Codes.Auth.PasswordTooShort
            or IdentityErrors.Codes.Auth.PasswordRequiresUniqueChars
            or IdentityErrors.Codes.Auth.PasswordRequiresNonAlphanumeric
            or IdentityErrors.Codes.Auth.PasswordRequiresDigit
            or IdentityErrors.Codes.Auth.PasswordRequiresLower
            or IdentityErrors.Codes.Auth.PasswordRequiresUpper
            or IdentityErrors.Codes.Auth.UsedBeforePassword
            or nameof(IdentityErrorDescriber.PasswordTooShort)
            or nameof(IdentityErrorDescriber.PasswordRequiresUniqueChars)
            or nameof(IdentityErrorDescriber.PasswordRequiresNonAlphanumeric)
            or nameof(IdentityErrorDescriber.PasswordRequiresDigit)
            or nameof(IdentityErrorDescriber.PasswordRequiresLower)
            or nameof(IdentityErrorDescriber.PasswordRequiresUpper) => passwordField,
            IdentityErrors.Codes.Auth.PasswordMismatch or nameof(IdentityErrorDescriber.PasswordMismatch) =>
                currentPasswordField,
            IdentityErrors.Codes.Auth.InvalidUsername or nameof(IdentityErrorDescriber.InvalidUserName) => "userName",
            IdentityErrors.Codes.Auth.InvalidEmail or nameof(IdentityErrorDescriber.InvalidEmail) => "email",
            IdentityErrors.Codes.Auth.InvalidRole or nameof(IdentityErrorDescriber.InvalidRoleName) => "role",
            _ => null,
        };
    }
}
