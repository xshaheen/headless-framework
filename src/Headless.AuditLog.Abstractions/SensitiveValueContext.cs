// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.AuditLog;

/// <summary>
/// Provides context to <see cref="AuditLogOptions.SensitiveValueTransformer"/>
/// for transforming a sensitive property value.
/// </summary>
/// <param name="EntityType">Entity type name, or the action when an explicit event has no entity type.</param>
/// <param name="PropertyName">Name of the sensitive property as captured, including its original casing.</param>
/// <param name="PropertyClrType">CLR type of the property, or <see cref="System.Text.Json.JsonElement"/> for explicit data.</param>
/// <param name="Value">The raw entity value or the matching JSON value for explicit data.</param>
public readonly record struct SensitiveValueContext(
    string EntityType,
    string PropertyName,
    Type PropertyClrType,
    object? Value
);
