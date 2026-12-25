// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;
using Microsoft.AspNetCore.Identity;

namespace Headless.Api.Identity;

/// <summary>
/// Extension methods for converting between <see cref="IdentityError"/>/<see cref="IdentityResult"/>
/// and the framework's <see cref="ErrorDescriptor"/>/<see cref="Result{T}"/> types.
/// </summary>
[PublicAPI]
public static class IdentityResultExtensions
{
    /// <summary>Converts an <see cref="ErrorDescriptor"/> to a <see cref="ParamsIdentityError"/>.</summary>
    /// <param name="error">The descriptor to convert.</param>
    /// <returns>A <see cref="ParamsIdentityError"/> carrying the same code, description, and params.</returns>
    public static ParamsIdentityError ToIdentityError(this ErrorDescriptor error)
    {
        return ParamsIdentityError.FromErrorDescriptor(error);
    }

    /// <summary>
    /// Converts an <see cref="IdentityError"/> to an <see cref="ErrorDescriptor"/>.
    /// When the error is a <see cref="ParamsIdentityError"/>, structured params are preserved.
    /// </summary>
    /// <param name="error">The identity error to convert.</param>
    /// <returns>An <see cref="ErrorDescriptor"/> with code and description from the identity error.</returns>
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
    /// <returns>An <see cref="ErrorDescriptor"/> with code, description, and all params.</returns>
    public static ErrorDescriptor ToErrorDescriptor(this ParamsIdentityError paramsError)
    {
        return paramsError.Params is { Count: > 0 }
            ? new ErrorDescriptor(paramsError.Code, paramsError.Description, paramsError.Params)
            : new ErrorDescriptor(paramsError.Code, paramsError.Description);
    }

    /// <summary>
    /// Converts an <see cref="IdentityResult"/> to a <see cref="Result{T}"/> with no value.
    /// </summary>
    /// <param name="result">The identity result to convert.</param>
    /// <returns>
    /// <see cref="Result.Success"/> when <see cref="IdentityResult.Succeeded"/> is <see langword="true"/>;
    /// otherwise a <see cref="ConflictError"/> that carries every converted <see cref="ErrorDescriptor"/>, or the
    /// unknown-error descriptor when Identity reports a failure without any error.
    /// </returns>
    public static Result<Success> ToResult(this IdentityResult result)
    {
        if (result.Succeeded)
        {
            return Result.Success;
        }

        ErrorDescriptor[] errors = [.. result.Errors.Select(error => error.ToErrorDescriptor())];

        // IdentityResult.Failed() with no argument is a failure that says nothing about its cause.
        return errors.Length > 0 ? Error.Conflict(errors) : Error.Conflict(GeneralErrors.UnknownError());
    }
}
