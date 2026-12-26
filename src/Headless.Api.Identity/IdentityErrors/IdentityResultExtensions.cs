// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Primitives;
using Microsoft.AspNetCore.Identity;

namespace Headless.Api.Identity;

/// <summary>
/// Extension methods for converting between <see cref="IdentityError"/>/<see cref="IdentityResult"/>
/// and the framework's <see cref="ErrorDescriptor"/>/<see cref="Result"/> types.
/// </summary>
[PublicAPI]
public static class IdentityResultExtensions
{
    /// <summary>Converts an <see cref="ErrorDescriptor"/> to a <see cref="ParamsIdentityError"/>.</summary>
    /// <param name="error">The descriptor to convert.</param>
    /// <returns>A <see cref="ParamsIdentityError"/> carrying the same code, message, and params.</returns>
    public static ParamsIdentityError ToIdentityError(this ErrorDescriptor error)
    {
        return ParamsIdentityError.FromErrorDescriptor(error);
    }

    /// <summary>
    /// Converts an <see cref="IdentityError"/> to an <see cref="ErrorDescriptor"/>.
    /// When the error is a <see cref="ParamsIdentityError"/>, structured params are preserved.
    /// </summary>
    /// <param name="error">The identity error to convert.</param>
    /// <returns>An <see cref="ErrorDescriptor"/> with the code and description of the identity error.</returns>
    public static ErrorDescriptor ToErrorDescriptor(this IdentityError error)
    {
        return error is ParamsIdentityError paramsError
            ? paramsError.ToErrorDescriptor()
            : new ErrorDescriptor(error.Code, error.Description);
    }

    /// <summary>
    /// Converts a <see cref="ParamsIdentityError"/> to an <see cref="ErrorDescriptor"/>,
    /// copying all structured params.
    /// </summary>
    /// <param name="paramsError">The params identity error to convert.</param>
    /// <returns>An <see cref="ErrorDescriptor"/> with code, message, and all params.</returns>
    public static ErrorDescriptor ToErrorDescriptor(this ParamsIdentityError paramsError)
    {
        return paramsError.Params is { Count: > 0 }
            ? new ErrorDescriptor(paramsError.Code, paramsError.Description, paramsError.Params)
            : new ErrorDescriptor(paramsError.Code, paramsError.Description);
    }

    /// <summary>
    /// Converts an <see cref="IdentityResult"/> to a <see cref="Result"/>: a <see cref="ValidationError"/> for input the
    /// caller can correct, else a <see cref="ConflictError"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A new password that breaks the policy, or was used before, is reported under <paramref name="passwordField"/>, an
    /// invalid username under <c>userName</c>, an invalid email under <c>email</c>, and an invalid role name under
    /// <c>role</c>. Every other failure, such as a taken username, a wrong current password, or an invalid token, is a
    /// conflict with the first error Identity reported, because a conflict names one rule. Identity checks a username
    /// before an email, so the same request always gets the same answer.
    /// </para>
    /// <para>
    /// When Identity reports both kinds, the result holds only the input failures: the caller corrects those first, and
    /// the next attempt reports the conflict if it still applies. Codes are recognized from both
    /// <see cref="HeadlessIdentityErrorDescriber"/> and Identity's own <see cref="IdentityErrorDescriber"/>.
    /// </para>
    /// </remarks>
    /// <param name="result">The identity result to convert.</param>
    /// <param name="passwordField">
    /// The request field the password came from, when it is not <c>password</c>; for example <c>newPassword</c>.
    /// </param>
    /// <returns>
    /// <see cref="Result.Success"/> when <see cref="IdentityResult.Succeeded"/> is <see langword="true"/>; otherwise the
    /// failure, with the unknown-error descriptor when Identity reports one without any error.
    /// </returns>
    /// <exception cref="ArgumentException"><paramref name="passwordField"/> is empty or white space.</exception>
    public static Result ToResult(this IdentityResult result, string passwordField = "password")
    {
        Argument.IsNotNull(result);
        Argument.IsNotNullOrWhiteSpace(passwordField);

        if (result.Succeeded)
        {
            return Result.Success;
        }

        var fields = result
            .Errors.Select(error => (Field: _GetInputField(error.Code, passwordField), Error: error))
            .Where(failure => failure.Field is not null)
            .GroupBy(failure => failure.Field!, failure => failure.Error.ToErrorDescriptor(), StringComparer.Ordinal)
            .ToDictionary(
                field => field.Key,
                IReadOnlyList<ErrorDescriptor> (field) => [.. field],
                StringComparer.Ordinal
            );

        if (fields.Count > 0)
        {
            return Error.Validation(fields);
        }

        // IdentityResult.Failed() with no argument is a failure that says nothing about its cause.
        return Error.Conflict(result.Errors.FirstOrDefault()?.ToErrorDescriptor() ?? GeneralErrors.UnknownError());
    }

    // The request field that broke a rule on its own, or null for a failure that depends on what is stored.
    private static string? _GetInputField(string code, string passwordField)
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
            IdentityErrors.Codes.Auth.InvalidUsername or nameof(IdentityErrorDescriber.InvalidUserName) => "userName",
            IdentityErrors.Codes.Auth.InvalidEmail or nameof(IdentityErrorDescriber.InvalidEmail) => "email",
            IdentityErrors.Codes.Auth.InvalidRole or nameof(IdentityErrorDescriber.InvalidRoleName) => "role",
            _ => null,
        };
    }
}
