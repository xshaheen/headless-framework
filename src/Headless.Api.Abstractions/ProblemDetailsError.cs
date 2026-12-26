// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json.Serialization;
using Headless.Checks;
using Headless.Primitives;

namespace Headless.Api;

/// <summary>
/// One error as a problem response writes it: the <c>error</c> member of a problem, and each item under a field of a
/// validation problem's <c>errors</c>.
/// </summary>
/// <remarks>
/// It is the only error shape on the wire, so a member an error type adds for the server never reaches a client.
/// <see cref="IProblemDetailsCreator.Normalize"/> writes it for every <see cref="ErrorDescriptor"/> it finds. Create one
/// yourself only for a problem that no <see cref="IProblemDetailsCreator"/> normalizes.
/// </remarks>
[PublicAPI]
public sealed record ProblemDetailsError
{
    /// <summary>The stable, machine-readable code to branch on, such as <c>user:duplicate_email</c>.</summary>
    public required string Code { get; init; }

    /// <summary>The human-readable message, in the language of the request.</summary>
    public required string Message { get; init; }

    /// <summary>The values the message was built from, keyed by camelCase name. Left out when there are none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, object?>? Params { get; init; }

    /// <summary>Creates the wire form of <paramref name="error"/>.</summary>
    /// <param name="error">The error to write.</param>
    /// <returns>The code and message of <paramref name="error"/>, with its params when it has any.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="error"/> is <see langword="null"/>.</exception>
    public static ProblemDetailsError From(ErrorDescriptor error)
    {
        Argument.IsNotNull(error);

        return new ProblemDetailsError
        {
            Code = error.Code,
            Message = error.Message,
            Params = error.Params is { Count: > 0 } parameters ? parameters : null,
        };
    }
}
