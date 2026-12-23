// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Generator.Primitives.Models;
using Headless.Generator.Primitives.Shared;
using Headless.SourceGenerators;
using Microsoft.CodeAnalysis;

namespace Headless.Generator.Primitives.Helpers;

internal static class DapperSourceFilesGeneratorEmitter
{
    private const string _HelperClassName = "AddPrimitivesDapperTypeHandlersHelper";
    private const string _HelperMethodName = "AddPrimitivesDapperTypeHandlers";

    private static string _CreateHelperNamespaceName(string assemblyName)
    {
        return $"{NamespaceName.From(assemblyName)}.Converters.Extensions";
    }

    private static string _CreateHandlerClassName(string className)
    {
        return $"{className}DapperTypeHandler";
    }

    /// <summary>Processes the Dapper converter for the specified generator data and source production context.</summary>
    internal static void AddDapperTypeHandlerConverter(this SourceProductionContext context, GeneratorData data)
    {
        var builder = new SourceCodeBuilder();

        builder.AppendSourceHeader("Primitives Generator");

        builder.AppendUsings([
            "System",
            "System.Globalization",
            data.Namespace,
            data.PrimitiveTypeNamespace,
            AbstractionConstants.Namespace,
        ]);

        builder.AppendNamespace(data.ConvertersNamespace);
        builder.AppendSummary($"Dapper TypeHandler for <see cref = \"{data.ClassName}\"/>");

        builder.AppendClass(
            isRecord: false,
            "public sealed",
            _CreateHandlerClassName(data.UnescapedClassName),
            $"{TypeNames.DapperTypeHandler}<{data.ClassName}>"
        );

        var parameterTypeName = data.IsValueType ? data.ClassName : data.ClassName + '?';

        // override SetValue method
        builder
            .AppendLine(
                $"public override void SetValue({TypeNames.IDbDataParameter} parameter, {parameterTypeName} value)"
            )
            .OpenBracket()
            // Bind the underlying value: the provider cannot bind the primitive itself.
            .AppendLine(
                data.IsValueType
                    ? $"parameter.Value = ({data.PrimitiveTypeFriendlyName})value;"
                    : $"parameter.Value = value is null ? null : ({data.PrimitiveTypeFriendlyName})value;"
            )
            .CloseBracket()
            .NewLine();

        // override Parse method
        builder
            .AppendLine($"public override {parameterTypeName} Parse(object value)")
            .OpenBracket()
            .AppendLine("return value switch")
            .OpenBracket(); // start switch expression

        ReadOnlySpan<string> switchCases = data.UnderlyingType switch
        {
            PrimitiveUnderlyingType.String => [$"string stringValue => new {data.ClassName}(stringValue)"],
            PrimitiveUnderlyingType.Guid =>
            [
                $"{TypeNames.Guid} guidValue => new {data.ClassName}(guidValue)",
                $"string stringValue when !string.IsNullOrEmpty(stringValue) && {TypeNames.Guid}.TryParse(stringValue, {StaticValues.InvariantCulture}, out var result) => new {data.ClassName}(result)",
            ],
            PrimitiveUnderlyingType.Boolean =>
            [
                $"bool boolValue => new {data.ClassName}(boolValue)",
                $"string stringValue when !string.IsNullOrEmpty(stringValue) && bool.TryParse(stringValue, out var result) => new {data.ClassName}(result)",
            ],
            PrimitiveUnderlyingType.Byte =>
            [
                $"byte byteValue => new {data.ClassName}(byteValue)",
                $"short shortValue and <= byte.MaxValue and >= byte.MinValue => new {data.ClassName}((byte)shortValue)",
                $"int intValue and <= byte.MaxValue and >= byte.MinValue => new {data.ClassName}((byte)intValue)",
                $"long longValue and <= byte.MaxValue and >= byte.MinValue => new {data.ClassName}((byte)longValue)",
                $"string stringValue when !string.IsNullOrEmpty(stringValue) && byte.TryParse(stringValue, {StaticValues.InvariantCulture}, out var result) => new {data.ClassName}(result)",
            ],
            PrimitiveUnderlyingType.Int16 =>
            [
                $"byte byteValue => new {data.ClassName}(byteValue)",
                $"short shortValue => new {data.ClassName}(shortValue)",
                $"int intValue and <= short.MaxValue and >= short.MinValue => new {data.ClassName}((short)intValue)",
                $"long longValue and <= short.MaxValue and >= short.MinValue => new {data.ClassName}((short)longValue)",
                $"decimal decimalValue and <= short.MaxValue and >= short.MinValue => new {data.ClassName}((short)decimalValue)",
                $"string stringValue when !string.IsNullOrEmpty(stringValue) && short.TryParse(stringValue, {StaticValues.InvariantCulture}, out var result) => new {data.ClassName}(result)",
            ],
            PrimitiveUnderlyingType.Int32 =>
            [
                $"byte byteValue => new {data.ClassName}(byteValue)",
                $"int intValue => new {data.ClassName}(intValue)",
                $"short shortValue => new {data.ClassName}(shortValue)",
                $"long longValue and <= int.MaxValue and >= int.MinValue => new {data.ClassName}((int)longValue)",
                $"decimal decimalValue and <= int.MaxValue and >= int.MinValue => new {data.ClassName}((int)decimalValue)",
                $"string stringValue when !string.IsNullOrEmpty(stringValue) && int.TryParse(stringValue, {StaticValues.InvariantCulture}, out var result) => new {data.ClassName}(result)",
            ],
            PrimitiveUnderlyingType.Int64 =>
            [
                $"byte byteValue => new {data.ClassName}(byteValue)",
                $"long longValue => new {data.ClassName}(longValue)",
                $"int intValue => new {data.ClassName}(intValue)",
                $"short shortValue => new {data.ClassName}(shortValue)",
                $"decimal decimalValue and <= long.MaxValue and >= long.MinValue => new {data.ClassName}((long)decimalValue)",
                $"string stringValue when !string.IsNullOrEmpty(stringValue) && long.TryParse(stringValue, {StaticValues.InvariantCulture}, out var result) => new {data.ClassName}(result)",
            ],
            PrimitiveUnderlyingType.Single =>
            [
                $"float floatValue => new {data.ClassName}(floatValue)",
                $"double doubleValue and >= float.MinValue and <= float.MaxValue => new {data.ClassName}((float)doubleValue)",
                $"byte byteValue => new {data.ClassName}(byteValue)",
                $"short shortValue => new {data.ClassName}(shortValue)",
                $"long longValue => new {data.ClassName}(longValue)",
                $"int intValue => new {data.ClassName}(intValue)",
                $"string stringValue when !string.IsNullOrEmpty(stringValue) && float.TryParse(stringValue, {StaticValues.InvariantCulture}, out var result) => new {data.ClassName}(result)",
            ],
            PrimitiveUnderlyingType.Double =>
            [
                $"double doubleValue => new {data.ClassName}(doubleValue)",
                $"float floatValue => new {data.ClassName}(floatValue)",
                $"byte byteValue => new {data.ClassName}(byteValue)",
                $"short shortValue => new {data.ClassName}(shortValue)",
                $"long longValue => new {data.ClassName}(longValue)",
                $"int intValue => new {data.ClassName}(intValue)",
                $"string stringValue when !string.IsNullOrEmpty(stringValue) && double.TryParse(stringValue, {StaticValues.InvariantCulture}, out var result) => new {data.ClassName}(result)",
            ],
            PrimitiveUnderlyingType.Char =>
            [
                $"char charValue => new {data.ClassName}(charValue)",
                $"string stringValue when !string.IsNullOrEmpty(stringValue) && char.TryParse(stringValue, out var charValue) => new {data.ClassName}(charValue)",
            ],
            PrimitiveUnderlyingType.DateTime =>
            [
                $"{TypeNames.DateTime} dateOnly => new {data.ClassName}(dateOnly)",
                $"{TypeNames.DateTimeOffset} dateTimeOffset => new {data.ClassName}(dateTimeOffset.DateTime)",
                $"""string stringValue when !string.IsNullOrEmpty(stringValue) && {TypeNames.DateTime}.TryParseExact(stringValue, "o", {StaticValues.InvariantCulture}, {StaticValues.AssumeLocal}, out var result) => new {data.ClassName}(result)""",
            ],
            PrimitiveUnderlyingType.DateTimeOffset =>
            [
                $"{TypeNames.DateTimeOffset} dateTimeOffset => new {data.ClassName}(dateTimeOffset)",
                $"""string stringValue when !string.IsNullOrEmpty(stringValue) && {TypeNames.DateTimeOffset}.TryParseExact(stringValue, "o", {StaticValues.InvariantCulture}, {StaticValues.AssumeLocal}, out var result) => new {data.ClassName}(result)""",
            ],
            PrimitiveUnderlyingType.DateOnly =>
            [
                $"{TypeNames.DateOnly} dateOnly => new {data.ClassName}(dateOnly)",
                $"{TypeNames.DateTime} dateTime => new {data.ClassName}({TypeNames.DateOnly}.FromDateTime(dateTime))",
                $"{TypeNames.DateTimeOffset} dateTimeOffset => new {data.ClassName}({TypeNames.DateOnly}.FromDateTime(dateTimeOffset.DateTime))",
                $"string stringValue when !string.IsNullOrEmpty(stringValue) && {TypeNames.DateOnly}.TryParse(stringValue, {StaticValues.InvariantCulture}, out var result) => new {data.ClassName}(result)",
            ],
            PrimitiveUnderlyingType.TimeOnly =>
            [
                $"{TypeNames.TimeOnly} timeOnly => new {data.ClassName}(timeOnly)",
                $"string stringValue when !string.IsNullOrEmpty(stringValue) && {TypeNames.TimeOnly}.TryParse(stringValue, {StaticValues.InvariantCulture}, out var result) => new {data.ClassName}(result)",
            ],
            PrimitiveUnderlyingType.TimeSpan =>
            [
                $"{TypeNames.TimeSpan} timeSpan => new {data.ClassName}(timeSpan)",
                $"string stringValue when !string.IsNullOrEmpty(stringValue) && {TypeNames.TimeSpan}.TryParse(stringValue, {StaticValues.InvariantCulture}, out var result) => new {data.ClassName}(result)",
            ],
            _ => [$"{data.PrimitiveTypeFriendlyName} primitiveValue => new {data.ClassName}(primitiveValue)"],
        };

        // Each arm is written without its separator so a new arm cannot forget it; the comma is added here.
        foreach (var arm in switchCases)
        {
            builder.AppendLine(arm + ",");
        }

        builder.AppendLine(
            $$"""_ => throw new global::System.InvalidCastException($"Unable to cast object of type {value.GetType()} to {{data.UnescapedClassName}}"),"""
        );

        builder.CloseExpressionBracket(); // end switch expression
        builder.CloseBracket(); // end Parse method
        builder.CloseBracket(); // end class

        context.AddSource(
            GeneratorData.HintName($"{data.ConvertersNamespace}.{_CreateHandlerClassName(data.UnescapedClassName)}"),
            builder.ToString()
        );
    }

    /// <summary>Generates the dapper type handlers add all helpers.</summary>
    internal static void AddDapperTypeHandlersHelper(
        this SourceProductionContext context,
        string assemblyName,
        List<GeneratorData> types,
        bool addAssemblyAttribute
    )
    {
        var builder = new SourceCodeBuilder();

        builder.AppendSourceHeader("Primitives Generator");

        // Handlers are referenced by full name: primitives that share a simple name in different namespaces would
        // make an imported short name ambiguous.

        if (addAssemblyAttribute)
        {
            builder.AppendLine($"[assembly: {AbstractionConstants.PrimitiveAssemblyAttributeFullName}]");
        }

        builder.AppendNamespace(_CreateHelperNamespaceName(assemblyName));

        builder.AppendSummary(
            $"Helper class providing methods to configure Dapper Type Handlers for Primitive types of {assemblyName}"
        );

        builder.AppendClass(isRecord: false, "public static", _HelperClassName);

        builder.AppendSummary(
            "Adds Dapper Type Handlers for specific custom types to ensure proper mapping to Dapper ORM."
        );

        builder.AppendLine($"public static void {_HelperMethodName}()");
        builder.OpenBracket(); // start method

        foreach (var data in types)
        {
            builder.AppendLine(
                $"global::Dapper.SqlMapper.AddTypeHandler(new global::{data.ConvertersNamespace}.{_CreateHandlerClassName(data.UnescapedClassName)}());"
            );
        }

        builder.CloseBracket(); // end method
        builder.CloseBracket(); // end class
        context.AddSource($"{_HelperClassName}.g.cs", builder.ToString());
    }
}
