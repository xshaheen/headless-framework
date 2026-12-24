// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Headless.Checks;
using Headless.Http;

namespace Headless.Testing;

/// <summary>
/// Asserts that a response is a framework problem: the expected status, an <c>application/problem+json</c> body, and
/// an error code, optionally on one field, in a single call.
/// </summary>
/// <remarks>
/// <para>
/// The assertion reads the framework's problem body. A code counts wherever the framework puts one: the single
/// <c>error</c> descriptor (401, 403, 404, 428, and similar answers), the <c>errors</c> list of a 409 conflict, or the
/// <c>errors</c> map of a 422 validation problem. That map is keyed by camelCase property path, such as <c>name</c> or
/// <c>address.street</c>, for a FluentValidation failure, and by the field name the application wrote for a failure
/// returned as a <c>Result&lt;T&gt;</c>. Only that map carries fields, so naming a field asserts a validation error on it.
/// </para>
/// <para>
/// Every failure message quotes the response body, and a missing code or field lists the errors the body does carry.
/// </para>
/// </remarks>
[PublicAPI]
public static class ProblemDetailsHttpAssertions
{
    /// <summary>
    /// Asserts that <paramref name="response"/> answers <paramref name="statusCode"/> with an
    /// <c>application/problem+json</c> body carrying <paramref name="errorCode"/>, on <paramref name="field"/> when
    /// one is given.
    /// </summary>
    /// <param name="response">The response to check. The body stays readable afterwards.</param>
    /// <param name="statusCode">The expected status, such as <see cref="HttpStatusCode.UnprocessableEntity"/>.</param>
    /// <param name="errorCode">The expected error code, such as <c>g:required</c>, compared ordinally.</param>
    /// <param name="field">
    /// The 422 <c>errors</c> key the code must be reported on, compared ordinally, such as <c>name</c>; or
    /// <see langword="null"/> to accept the code anywhere in the body.
    /// </param>
    /// <param name="cancellationToken">Cancels reading the body.</param>
    /// <returns>A task that faults with an assertion failure when the response is not that problem.</returns>
    public static async Task ShouldBeProblemAsync(
        HttpResponseMessage response,
        HttpStatusCode statusCode,
        string errorCode,
        string? field = null,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(response);
        Argument.IsNotNullOrWhiteSpace(errorCode);

        if (field is not null)
        {
            Argument.IsNotNullOrWhiteSpace(field);
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var expected = _DescribeExpected(response, statusCode, errorCode, field);

        if (response.StatusCode != statusCode)
        {
            _Fail($"{expected}, but it answered {HttpAssertionSupport.Format(response.StatusCode)}.", body);
        }

        var mediaType = response.Content.Headers.ContentType?.MediaType;

        if (!string.Equals(mediaType, ContentTypes.Applications.ProblemJson, StringComparison.OrdinalIgnoreCase))
        {
            var actual = mediaType is null ? "no content type" : $"content type \"{mediaType}\"";
            _Fail($"{expected}, but it has {actual} instead of \"{ContentTypes.Applications.ProblemJson}\".", body);
        }

        var errors = _ReadErrors(body);

        if (errors is null)
        {
            _Fail($"{expected}, but its body is not a JSON object.", body);
        }

        var found = errors.Exists(error =>
            string.Equals(error.Code, errorCode, StringComparison.Ordinal)
            && (field is null || string.Equals(error.Field, field, StringComparison.Ordinal))
        );

        if (!found)
        {
            var carried = errors.Count == 0 ? "it carries no error code" : $"it carries {_DescribeErrors(errors)}";

            _Fail($"{expected}, but {carried}.", body);
        }
    }

    private static string _DescribeExpected(
        HttpResponseMessage response,
        HttpStatusCode statusCode,
        string errorCode,
        string? field
    )
    {
        var target = response.RequestMessage is { } request ? $"{request.Method} {request.RequestUri}" : "the response";
        var on = field is null ? "" : $" on field \"{field}\"";

        return $"Expected {target} to be a {HttpAssertionSupport.Format(statusCode)} problem with error code "
            + $"\"{errorCode}\"{on}";
    }

    private static List<ProblemError>? _ReadErrors(string body)
    {
        try
        {
            return JsonNode.Parse(body) is JsonObject problem ? HttpAssertionSupport.ReadErrors(problem) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // Groups the codes by field so a near miss, such as the right code on another field, reads at a glance.
    private static string _DescribeErrors(List<ProblemError> errors)
    {
        var groups = errors
            .GroupBy(error => error.Field)
            .Select(group => $"{group.Key ?? "(no field)"}: [{string.Join(", ", group.Select(error => error.Code))}]");

        return string.Join("; ", groups);
    }

    [DoesNotReturn]
    private static void _Fail(string message, string body) =>
        HttpAssertionSupport.Fail($"{message}{Environment.NewLine}Body: {(body.Length == 0 ? "<empty>" : body)}");
}
