// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Primitives;
using Microsoft.AspNetCore.Identity;

namespace Headless.Api.Identity;

/// <summary>
/// An <see cref="IdentityError"/> that carries a framework <see cref="Primitives.Error"/>, so its kind and its params
/// survive the trip through Identity. Create it with <see cref="IdentityResultExtensions.ToIdentityError"/>.
/// </summary>
public sealed class ParamsIdentityError : IdentityError
{
    /// <summary>Wraps <paramref name="error"/>, with its code and message as the code and description.</summary>
    /// <param name="error">The error to carry.</param>
    /// <exception cref="ArgumentNullException"><paramref name="error"/> is <see langword="null"/>.</exception>
    public ParamsIdentityError(Error error)
    {
        Error = Argument.IsNotNull(error);
        Code = error.Code;
        Description = error.Message;
    }

    /// <summary>The error this one carries.</summary>
    public Error Error { get; }

    /// <summary>The error's parameters, such as <c>minLength</c>, or <see langword="null"/> when it has none.</summary>
    public IReadOnlyDictionary<string, object?>? Params => Error.Params;
}
