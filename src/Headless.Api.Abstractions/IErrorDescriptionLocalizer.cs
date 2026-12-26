// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;

namespace Headless.Api;

/// <summary>
/// Localizes the message of an <see cref="Error"/> before it is written to a
/// <c>ProblemDetails</c> response.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="IProblemDetailsCreator.Normalize"/> calls this for every error in the response's
/// <c>error</c> and <c>errors</c> extensions, so the factories on <see cref="IProblemDetailsCreator"/>,
/// the Minimal API <c>ToHttpResult</c> bridge, and the MVC <c>ToActionResult</c> bridge all apply it.
/// Framework error codes already resolve their messages from localized resources; implement this
/// to localize your own application's codes.
/// </para>
/// <para>
/// Key the lookup on <see cref="Error.Code"/>. The code and parameters are never
/// changed, so clients that branch on the code are unaffected. The default registration returns
/// <see langword="null"/> for every error. The implementation is resolved as a singleton and
/// is called concurrently, so read the culture per call (for example from
/// <see cref="System.Globalization.CultureInfo.CurrentUICulture"/>) rather than capturing it.
/// </para>
/// </remarks>
public interface IErrorDescriptionLocalizer
{
    /// <summary>Returns the localized message for <paramref name="error"/>.</summary>
    /// <param name="error">The error about to be written to the response.</param>
    /// <returns>
    /// The localized message, or <see langword="null"/> to keep <see cref="Error.Message"/>.
    /// </returns>
    string? Localize(Error error);
}
