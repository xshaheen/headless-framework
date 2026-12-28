// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Http;

namespace Headless.Dashboard;

/// <summary>
/// The JSON body of a command, confirm, or chunk call. Each endpoint names the fields its call takes and checks the
/// call's other rules itself.
/// </summary>
internal sealed record CommandCallBody
{
    /// <summary>The ids to act on, de-duplicated in their given order; <see langword="null"/> when none were sent.</summary>
    public IReadOnlyList<string>? Ids { get; init; }

    /// <summary>The filter to act over, cloned from the body; <see langword="null"/> when none (or a JSON null) was sent.</summary>
    public JsonElement? Filter { get; init; }

    public JsonElement? Arguments { get; init; }

    public string? Reason { get; init; }

    public bool Confirmed { get; init; }

    public long? TypedCount { get; init; }

    public string? Token { get; init; }

    public string? Cursor { get; init; }

    /// <summary>Reads the request body of a call that takes <paramref name="fields"/>.</summary>
    /// <returns>
    /// The body, or one error for each field the call does not take or that has the wrong JSON type, or the error of a
    /// body that is not a JSON object.
    /// </returns>
    public static async Task<(CommandCallBody? Body, IReadOnlyList<CommandFieldError> Errors)> ReadAsync(
        HttpRequest request,
        IReadOnlyCollection<string> fields,
        CancellationToken cancellationToken
    )
    {
        JsonDocument document;

        try
        {
            document = await JsonDocument
                .ParseAsync(
                    request.Body,
                    new JsonDocumentOptions { AllowDuplicateProperties = false },
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return (
                null,
                [
                    new CommandFieldError(
                        DashboardValidation.BodyField,
                        DashboardValidation.JsonRule,
                        "The request body must be a JSON object that names each field once."
                    ),
                ]
            );
        }

        using (document)
        {
            var root = document.RootElement;

            if (root.ValueKind != JsonValueKind.Object || !HasValidUtf16Strings(root))
            {
                return (
                    null,
                    [
                        new CommandFieldError(
                            DashboardValidation.BodyField,
                            DashboardValidation.JsonRule,
                            "The request body must be a JSON object that names each field once."
                        ),
                    ]
                );
            }

            // Dropping a field sent in the wrong place would run the call without it. A Duplicate whose scheduledAt is
            // beside the ids, not in the arguments, would start at once, and a confirm with ids beside its filter would
            // cover every row the filter matches.
            var errors = root.EnumerateObject()
                .Select(static field => field.Name)
                .Except(fields, StringComparer.Ordinal)
                .Select(name => new CommandFieldError(
                    name,
                    DashboardValidation.InvalidRule,
                    $"'{name}' is not a field of this call. Its fields are {string.Join(", ", fields)}."
                ))
                .ToList();
            var cursor = _String(root, "cursor", errors);

            if (cursor is { Length: > CommandRules.MaxCursorLength })
            {
                errors.Add(
                    new CommandFieldError(
                        "cursor",
                        DashboardValidation.MaxLengthRule,
                        $"The cursor must be at most {CommandRules.MaxCursorLength} characters."
                    )
                );
            }

            var body = new CommandCallBody
            {
                Ids = _Ids(root, errors),
                Filter = _Value(root, "filter"),
                Arguments = _Value(root, "arguments"),
                Reason = _String(root, "reason", errors),
                Confirmed = _Boolean(root, "confirmed", errors),
                TypedCount = _Integer(root, "typedCount", errors),
                Token = _String(root, "token", errors),
                Cursor = cursor,
            };

            // The first error of a field is its only one: telling a caller the right type of a field the call does not
            // take would ask for the field again.
            return errors.Count == 0
                ? (body, [])
                : (null, [.. errors.DistinctBy(static error => error.Field, StringComparer.Ordinal)]);
        }
    }

    /// <summary>
    /// Verifies that every JSON string value and property name inside <paramref name="element"/> decodes to valid
    /// UTF-16 text, catching unpaired UTF-16 surrogates that <c>JsonDocument.Parse</c> defers until
    /// <see cref="JsonElement.GetString"/> is called.
    /// </summary>
    internal static bool HasValidUtf16Strings(JsonElement element)
    {
        try
        {
            _ValidateStrings(element);
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static void _ValidateStrings(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                _ = element.GetString();
                break;

            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    _ = property.Name;
                    _ValidateStrings(property.Value);
                }

                break;

            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    _ValidateStrings(item);
                }

                break;
        }
    }

    private static JsonElement? _Value(JsonElement root, string name)
    {
        return root.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? value.Clone() : null;
    }

    private static string? _String(JsonElement root, string name, List<CommandFieldError> errors)
    {
        if (_Value(root, name) is not { } value)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            errors.Add(new CommandFieldError(name, "type", $"'{name}' must be a string."));
            return null;
        }

        return value.GetString();
    }

    private static bool _Boolean(JsonElement root, string name, List<CommandFieldError> errors)
    {
        if (_Value(root, name) is not { } value)
        {
            return false;
        }

        if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            errors.Add(new CommandFieldError(name, "type", $"'{name}' must be a boolean."));
            return false;
        }

        return value.GetBoolean();
    }

    private static long? _Integer(JsonElement root, string name, List<CommandFieldError> errors)
    {
        if (_Value(root, name) is not { } value)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var number))
        {
            errors.Add(new CommandFieldError(name, "type", $"'{name}' must be an integer."));
            return null;
        }

        return number;
    }

    private static List<string>? _Ids(JsonElement root, List<CommandFieldError> errors)
    {
        if (_Value(root, "ids") is not { } value)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.Array)
        {
            errors.Add(new CommandFieldError("ids", "type", "'ids' must be an array of strings."));
            return null;
        }

        var ids = new List<string>(value.GetArrayLength());
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
            {
                errors.Add(new CommandFieldError("ids", "type", "'ids' must be an array of non-empty strings."));
                return null;
            }

            var id = item.GetString()!;

            // A repeated id is one row: counting it twice would inflate the count the operator confirms.
            if (seen.Add(id))
            {
                ids.Add(id);
            }
        }

        return ids;
    }
}
