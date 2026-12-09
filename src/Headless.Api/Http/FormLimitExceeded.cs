// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;

namespace Headless.Api;

/// <summary>
/// Recognizes the exception ASP.NET Core's form reader throws when a form runs past a <see cref="FormOptions"/> limit
/// (value count, key or value length, multipart body, header, or boundary length), so the request is answered 413
/// instead of 400 or 500.
/// </summary>
/// <remarks>
/// ASP.NET Core throws a plain <see cref="InvalidDataException"/> for these limits and for a malformed form alike, and
/// application code may throw one for its own reasons. Only an exception thrown inside the form reader's assemblies
/// whose message has a limit message's shape counts. The shape is matched from the start of the message, because a
/// malformed-form message can echo text the client sent ("Invalid header line: …"). A runtime that cannot report where
/// the exception was thrown leaves it unrecognized, which keeps the status ASP.NET Core would have answered.
/// </remarks>
internal static partial class FormLimitExceeded
{
    // FormReader, FormPipeReader, and MultipartReaderStream throw the limit errors; FormFeature throws the boundary one.
    private static readonly Assembly _WebUtilities = typeof(FormReader).Assembly;
    private static readonly Assembly _Http = typeof(FormFeature).Assembly;

    /// <summary>Whether <paramref name="exception"/> is the form reader refusing a form over its limits.</summary>
    public static bool Is([NotNullWhen(true)] Exception? exception)
    {
        if (exception?.GetType() != typeof(InvalidDataException) || !_LimitMessage.IsMatch(exception.Message))
        {
            return false;
        }

        var origin = exception.TargetSite?.DeclaringType?.Assembly;

        return origin == _WebUtilities || origin == _Http;
    }

    // "Form value count limit 1024 exceeded.", "Multipart body length limit 134217728 exceeded.", "Line length limit
    // 100 exceeded.", "The stream exceeded the data limit 1024.": the messages ASP.NET Core writes for its limits.
    [GeneratedRegex(
        "^(?:(?:Form|Multipart|Line)(?: [a-z]+)* limit [0-9]+ exceeded\\.|The stream exceeded the data limit [0-9]+)",
        RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture,
        100
    )]
    private static partial Regex _LimitMessage { get; }
}
