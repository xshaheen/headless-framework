// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.AuditLog;

internal static class ExplicitAuditLogData
{
    public static Dictionary<string, object?>? Sanitize(AuditLogWriteRequest request, AuditLogOptions options)
    {
        if (request.Data is null || options.SensitiveDataKeys.Count == 0)
        {
            return request.Data;
        }

        // Match the names storage sees, including renamed CLR properties and objects nested in arrays.
        // Snapshot before enrichment so a later edit to the caller's payload cannot bypass the policy.
        var data = JsonSerializer.SerializeToElement(request.Data, AuditLogJson.SerializerOptions);
        return sanitizeObject(data);

        Dictionary<string, object?> sanitizeObject(JsonElement element)
        {
            var result = new Dictionary<string, object?>(StringComparer.Ordinal);

            foreach (var property in element.EnumerateObject())
            {
                var name = property.Name;
                if (!options.SensitiveDataKeys.Contains(name))
                {
                    result.Add(name, sanitizeValue(property.Value));
                    continue;
                }

                switch (options.SensitiveDataStrategy)
                {
                    case SensitiveDataStrategy.Exclude:
                        break;
                    case SensitiveDataStrategy.Redact:
                        result.Add(name, "***");
                        break;
                    case SensitiveDataStrategy.Transform:
                        var transform =
                            options.SensitiveValueTransformer
                            ?? throw new InvalidOperationException("Transform requires a SensitiveValueTransformer.");
                        var context = new SensitiveValueContext(
                            request.EntityType ?? request.Action,
                            name,
                            typeof(JsonElement),
                            property.Value
                        );
                        result.Add(name, transform(context));
                        break;
                    default:
                        throw new InvalidOperationException(
                            $"Unsupported sensitive data strategy '{options.SensitiveDataStrategy}'."
                        );
                }
            }

            return result;
        }

        object? sanitizeValue(JsonElement value) =>
            value.ValueKind switch
            {
                JsonValueKind.Object => sanitizeObject(value),
                JsonValueKind.Array => value.EnumerateArray().Select(sanitizeValue).ToArray(),
                JsonValueKind.Null => null,
                _ => value,
            };
    }
}
