// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;

namespace Headless.Testing;

/// <summary>Reads framework problem bodies and reports assertion failures for the HTTP assertions.</summary>
internal static class HttpAssertionSupport
{
    /// <summary>
    /// Reads the two places the framework puts error codes: the single <c>error</c>, and a validation problem's
    /// <c>errors</c> map from field to its errors.
    /// </summary>
    public static List<ProblemError> ReadErrors(JsonObject problem)
    {
        List<ProblemError> errors = [];

        if (problem["error"] is JsonObject single && _Code(single) is { } singleCode)
        {
            errors.Add(new ProblemError(Field: null, singleCode));
        }

        if (problem["errors"] is JsonObject byField)
        {
            foreach (var (field, entries) in byField)
            {
                if (entries is JsonArray fieldErrors)
                {
                    errors.AddRange(_Codes(fieldErrors).Select(code => new ProblemError(field, code)));
                }
            }
        }

        return errors;
    }

    /// <summary>Reads the error codes of <paramref name="body"/>, or none when it is not a JSON object.</summary>
    public static List<string> ReadErrorCodes(string body)
    {
        try
        {
            return JsonNode.Parse(body) is JsonObject json ? [.. ReadErrors(json).Select(error => error.Code)] : [];
        }
        catch (JsonException)
        {
            // A non-JSON body carries no framework code.
            return [];
        }
    }

    public static string Format(HttpStatusCode status) =>
        ((int)status).ToString(CultureInfo.InvariantCulture) + " " + status;

    [DoesNotReturn]
    public static void Fail(string message)
    {
        AssertionEngine.TestFramework.Throw(message);
        throw new InvalidOperationException(message);
    }

    private static IEnumerable<string> _Codes(JsonArray entries)
    {
        foreach (var entry in entries)
        {
            if (entry is JsonObject error && _Code(error) is { } code)
            {
                yield return code;
            }
        }
    }

    private static string? _Code(JsonObject error) =>
        error["code"] is JsonValue value && value.TryGetValue<string>(out var code) ? code : null;
}
