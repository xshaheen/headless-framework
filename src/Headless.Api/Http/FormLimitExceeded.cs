// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;

namespace Headless.Api;

/// <summary>
/// Recognizes the exception ASP.NET Core throws when a form runs past a <see cref="FormOptions"/> limit (value count,
/// key or value length, multipart body, header, or boundary length, or the <see cref="FormOptions.BufferBodyLengthLimit"/>
/// of a buffered form), so the request is answered 413 instead of 400 or 500.
/// </summary>
/// <remarks>
/// <para>
/// The form reader throws a plain <see cref="InvalidDataException"/> for these limits and for a malformed form alike.
/// Only that exact type with a limit message's shape counts. The shape is matched from the start of the message,
/// because a malformed-form message can echo text the client sent ("Invalid header line: …").
/// </para>
/// <para>
/// With <see cref="FormOptions.BufferBody"/> on, the stream that buffers the body throws a plain
/// <see cref="IOException"/> instead, the same type a dropped connection throws. Only that exact type and message,
/// thrown by <see cref="FileBufferingReadStream"/> itself, counts. The response-side
/// <see cref="FileBufferingWriteStream"/> writes the same message, and an <see cref="IOException"/> the application
/// throws comes from its own code, so neither is a form over its limits.
/// </para>
/// </remarks>
internal static partial class FormLimitExceeded
{
    private const string _BufferLimitMessage = "Buffer limit exceeded.";

    /// <summary>Whether <paramref name="exception"/> is ASP.NET Core refusing a form over its limits.</summary>
    public static bool Is([NotNullWhen(true)] Exception? exception)
    {
        if (exception is null)
        {
            return false;
        }

        var type = exception.GetType();

        if (type == typeof(InvalidDataException))
        {
            return _LimitMessage.IsMatch(exception.Message);
        }

        return type == typeof(IOException)
            && string.Equals(exception.Message, _BufferLimitMessage, StringComparison.Ordinal)
            && _ThrownByBufferingReadStream(exception);
    }

    private static bool _ThrownByBufferingReadStream(Exception exception)
    {
        // ReadAsync throws from its compiler-generated state machine, a type nested in the stream; Read throws from the
        // stream itself.
        for (var type = exception.TargetSite?.DeclaringType; type is not null; type = type.DeclaringType)
        {
            if (type == typeof(FileBufferingReadStream))
            {
                return true;
            }
        }

        return false;
    }

    // "Form value count limit 1024 exceeded.", "Multipart body length limit 134217728 exceeded.", "Line length limit
    // 100 exceeded.", "The stream exceeded the data limit 1024.": the messages ASP.NET Core writes for its limits.
    [GeneratedRegex(
        "^(?:(?:Form|Multipart|Line)(?: [a-z]+)* limit [0-9]+ exceeded\\.|The stream exceeded the data limit [0-9]+)",
        RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture,
        matchTimeoutMilliseconds: Timeout.Infinite
    )]
    private static partial Regex _LimitMessage { get; }
}
