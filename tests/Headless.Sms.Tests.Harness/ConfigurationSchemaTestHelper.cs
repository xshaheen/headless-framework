// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using NJsonSchema;

namespace Tests;

public static class ConfigurationSchemaTestHelper
{
    public static async Task<string> ReadSchemaJsonAsync(string packageName, CancellationToken cancellationToken)
    {
        var schemaPath = RepositoryFiles.FullPath($"src/{packageName}/ConfigurationSchema.json");
        File.Exists(schemaPath).Should().BeTrue($"expected generated schema at '{schemaPath}'");

        return await File.ReadAllTextAsync(schemaPath, cancellationToken);
    }

    public static JsonElement GetSectionElement(JsonDocument document, string sectionPath)
    {
        var current = document.RootElement;

        foreach (var segment in sectionPath.Split(':', StringSplitOptions.RemoveEmptyEntries))
        {
            current = current.GetProperty("properties").GetProperty(segment);
        }

        return current;
    }

    public static void AssertAllPropertiesHaveDescriptions(JsonElement sectionElement)
    {
        var props = sectionElement.GetProperty("properties");

        foreach (var property in props.EnumerateObject())
        {
            property.Value.GetProperty("description").GetString().Should().NotBeNullOrWhiteSpace();
        }
    }

    public static async Task AssertPayloadsAsync(
        string schemaJson,
        string validDefaultPayload,
        string validNamedPayload,
        string unknownDefaultKeyPayload,
        string unknownNamedKeyPayload,
        CancellationToken cancellationToken,
        params string[] invalidPayloads
    )
    {
        var schema = await JsonSchema.FromJsonAsync(schemaJson, cancellationToken);

        schema.Validate(validDefaultPayload).Should().BeEmpty();
        schema.Validate(validNamedPayload).Should().BeEmpty();
        schema.Validate(unknownDefaultKeyPayload).Should().NotBeEmpty();
        schema.Validate(unknownNamedKeyPayload).Should().NotBeEmpty();

        foreach (var invalidPayload in invalidPayloads)
        {
            schema.Validate(invalidPayload).Should().NotBeEmpty();
        }
    }
}
