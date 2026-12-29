// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Generators;
using Headless.Primitives.Generator.Models;
using Headless.Primitives.Generator.Shared;
using Microsoft.CodeAnalysis;

namespace Headless.Primitives.Generator.Helpers;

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
            data.PrimitiveTypeNamespace,
            AbstractionConstants.Namespace,
        ]);

        var primitiveName = $"global::{data.FullyQualifiedName}";

        builder.AppendNamespace(data.ConvertersNamespace);
        builder.AppendSummary($"Dapper TypeHandler for <see cref = \"{primitiveName}\"/>");

        builder.AppendClass(
            isRecord: false,
            $"{data.ConverterAccessibility} sealed",
            _CreateHandlerClassName(data.UnescapedClassName),
            $"{TypeNames.DapperTypeHandler}<{primitiveName}>"
        );

        var parameterTypeName = data.IsValueType ? primitiveName : primitiveName + '?';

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
            PrimitiveUnderlyingType.String => [$"string stringValue => new {primitiveName}(stringValue)"],
            PrimitiveUnderlyingType.Guid =>
            [
                $"{TypeNames.Guid} guidValue => new {primitiveName}(guidValue)",
                $"string stringValue when !string.IsNullOrEmpty(stringValue) && {TypeNames.Guid}.TryParse(stringValue, {StaticValues.InvariantCulture}, out var result) => new {primitiveName}(result)",
            ],
            PrimitiveUnderlyingType.Boolean =>
            [
                $"bool boolValue => new {primitiveName}(boolValue)",
                $"string stringValue when !string.IsNullOrEmpty(stringValue) && bool.TryParse(stringValue, out var result) => new {primitiveName}(result)",
            ],
            PrimitiveUnderlyingType.Byte =>
            [
                $"byte byteValue => new {primitiveName}(byteValue)",
                $"short shortValue and <= byte.MaxValue and >= byte.MinValue => new {primitiveName}((byte)shortValue)",
                $"int intValue and <= byte.MaxValue and >= byte.MinValue => new {primitiveName}((byte)intValue)",
                $"long longValue and <= byte.MaxValue and >= byte.MinValue => new {primitiveName}((byte)longValue)",
                $"decimal decimalValue and <= byte.MaxValue and >= byte.MinValue when decimal.Truncate(decimalValue) == decimalValue => new {primitiveName}((byte)decimalValue)",
                $"string stringValue when !string.IsNullOrEmpty(stringValue) && byte.TryParse(stringValue, {StaticValues.InvariantCulture}, out var result) => new {primitiveName}(result)",
            ],
            PrimitiveUnderlyingType.SByte =>
            [
                $"sbyte sbyteValue => new {primitiveName}(sbyteValue)",
                $"short shortValue and <= sbyte.MaxValue and >= sbyte.MinValue => new {primitiveName}((sbyte)shortValue)",
                $"int intValue and <= sbyte.MaxValue and >= sbyte.MinValue => new {primitiveName}((sbyte)intValue)",
                $"long longValue and <= sbyte.MaxValue and >= sbyte.MinValue => new {primitiveName}((sbyte)longValue)",
                $"decimal decimalValue and <= sbyte.MaxValue and >= sbyte.MinValue when decimal.Truncate(decimalValue) == decimalValue => new {primitiveName}((sbyte)decimalValue)",
                $"string stringValue when !string.IsNullOrEmpty(stringValue) && sbyte.TryParse(stringValue, {StaticValues.InvariantCulture}, out var result) => new {primitiveName}(result)",
            ],
            PrimitiveUnderlyingType.Int16 =>
            [
                $"byte byteValue => new {primitiveName}(byteValue)",
                $"short shortValue => new {primitiveName}(shortValue)",
                $"int intValue and <= short.MaxValue and >= short.MinValue => new {primitiveName}((short)intValue)",
                $"long longValue and <= short.MaxValue and >= short.MinValue => new {primitiveName}((short)longValue)",
                $"decimal decimalValue and <= short.MaxValue and >= short.MinValue when decimal.Truncate(decimalValue) == decimalValue => new {primitiveName}((short)decimalValue)",
                $"string stringValue when !string.IsNullOrEmpty(stringValue) && short.TryParse(stringValue, {StaticValues.InvariantCulture}, out var result) => new {primitiveName}(result)",
            ],
            PrimitiveUnderlyingType.UInt16 =>
            [
                $"ushort ushortValue => new {primitiveName}(ushortValue)",
                $"byte byteValue => new {primitiveName}(byteValue)",
                $"short shortValue and >= 0 => new {primitiveName}((ushort)shortValue)",
                $"int intValue and <= ushort.MaxValue and >= ushort.MinValue => new {primitiveName}((ushort)intValue)",
                $"long longValue and <= ushort.MaxValue and >= ushort.MinValue => new {primitiveName}((ushort)longValue)",
                $"decimal decimalValue and <= ushort.MaxValue and >= ushort.MinValue when decimal.Truncate(decimalValue) == decimalValue => new {primitiveName}((ushort)decimalValue)",
                $"string stringValue when !string.IsNullOrEmpty(stringValue) && ushort.TryParse(stringValue, {StaticValues.InvariantCulture}, out var result) => new {primitiveName}(result)",
            ],
            PrimitiveUnderlyingType.Int32 =>
            [
                $"byte byteValue => new {primitiveName}(byteValue)",
                $"int intValue => new {primitiveName}(intValue)",
                $"short shortValue => new {primitiveName}(shortValue)",
                $"long longValue and <= int.MaxValue and >= int.MinValue => new {primitiveName}((int)longValue)",
                $"decimal decimalValue and <= int.MaxValue and >= int.MinValue when decimal.Truncate(decimalValue) == decimalValue => new {primitiveName}((int)decimalValue)",
                $"string stringValue when !string.IsNullOrEmpty(stringValue) && int.TryParse(stringValue, {StaticValues.InvariantCulture}, out var result) => new {primitiveName}(result)",
            ],
            PrimitiveUnderlyingType.UInt32 =>
            [
                $"uint uintValue => new {primitiveName}(uintValue)",
                $"byte byteValue => new {primitiveName}(byteValue)",
                $"ushort ushortValue => new {primitiveName}(ushortValue)",
                $"short shortValue and >= 0 => new {primitiveName}((uint)shortValue)",
                $"int intValue and >= 0 => new {primitiveName}((uint)intValue)",
                $"long longValue and <= uint.MaxValue and >= uint.MinValue => new {primitiveName}((uint)longValue)",
                $"decimal decimalValue and <= uint.MaxValue and >= uint.MinValue when decimal.Truncate(decimalValue) == decimalValue => new {primitiveName}((uint)decimalValue)",
                $"string stringValue when !string.IsNullOrEmpty(stringValue) && uint.TryParse(stringValue, {StaticValues.InvariantCulture}, out var result) => new {primitiveName}(result)",
            ],
            PrimitiveUnderlyingType.Int64 =>
            [
                $"byte byteValue => new {primitiveName}(byteValue)",
                $"long longValue => new {primitiveName}(longValue)",
                $"int intValue => new {primitiveName}(intValue)",
                $"short shortValue => new {primitiveName}(shortValue)",
                $"decimal decimalValue and <= long.MaxValue and >= long.MinValue when decimal.Truncate(decimalValue) == decimalValue => new {primitiveName}((long)decimalValue)",
                $"string stringValue when !string.IsNullOrEmpty(stringValue) && long.TryParse(stringValue, {StaticValues.InvariantCulture}, out var result) => new {primitiveName}(result)",
            ],
            PrimitiveUnderlyingType.UInt64 =>
            [
                $"ulong ulongValue => new {primitiveName}(ulongValue)",
                $"byte byteValue => new {primitiveName}(byteValue)",
                $"ushort ushortValue => new {primitiveName}(ushortValue)",
                $"uint uintValue => new {primitiveName}(uintValue)",
                $"short shortValue and >= 0 => new {primitiveName}((ulong)shortValue)",
                $"int intValue and >= 0 => new {primitiveName}((ulong)intValue)",
                $"long longValue and >= 0 => new {primitiveName}((ulong)longValue)",
                $"decimal decimalValue and <= ulong.MaxValue and >= ulong.MinValue when decimal.Truncate(decimalValue) == decimalValue => new {primitiveName}((ulong)decimalValue)",
                $"string stringValue when !string.IsNullOrEmpty(stringValue) && ulong.TryParse(stringValue, {StaticValues.InvariantCulture}, out var result) => new {primitiveName}(result)",
            ],
            PrimitiveUnderlyingType.Decimal =>
            [
                $"decimal decimalValue => new {primitiveName}(decimalValue)",
                $"byte byteValue => new {primitiveName}(byteValue)",
                $"sbyte sbyteValue => new {primitiveName}(sbyteValue)",
                $"short shortValue => new {primitiveName}(shortValue)",
                $"ushort ushortValue => new {primitiveName}(ushortValue)",
                $"int intValue => new {primitiveName}(intValue)",
                $"uint uintValue => new {primitiveName}(uintValue)",
                $"long longValue => new {primitiveName}(longValue)",
                $"ulong ulongValue => new {primitiveName}(ulongValue)",
                $"float floatValue and > (float)decimal.MinValue and < (float)decimal.MaxValue => new {primitiveName}((decimal)floatValue)",
                $"double doubleValue and > (double)decimal.MinValue and < (double)decimal.MaxValue => new {primitiveName}((decimal)doubleValue)",
                $"string stringValue when !string.IsNullOrEmpty(stringValue) && decimal.TryParse(stringValue, {StaticValues.InvariantCulture}, out var result) => new {primitiveName}(result)",
            ],
            PrimitiveUnderlyingType.Single =>
            [
                $"float floatValue => new {primitiveName}(floatValue)",
                $"double doubleValue and >= float.MinValue and <= float.MaxValue => new {primitiveName}((float)doubleValue)",
                $"byte byteValue => new {primitiveName}(byteValue)",
                $"short shortValue => new {primitiveName}(shortValue)",
                $"long longValue => new {primitiveName}(longValue)",
                $"int intValue => new {primitiveName}(intValue)",
                $"string stringValue when !string.IsNullOrEmpty(stringValue) && float.TryParse(stringValue, {StaticValues.InvariantCulture}, out var result) => new {primitiveName}(result)",
            ],
            PrimitiveUnderlyingType.Double =>
            [
                $"double doubleValue => new {primitiveName}(doubleValue)",
                $"float floatValue => new {primitiveName}(floatValue)",
                $"byte byteValue => new {primitiveName}(byteValue)",
                $"short shortValue => new {primitiveName}(shortValue)",
                $"long longValue => new {primitiveName}(longValue)",
                $"int intValue => new {primitiveName}(intValue)",
                $"string stringValue when !string.IsNullOrEmpty(stringValue) && double.TryParse(stringValue, {StaticValues.InvariantCulture}, out var result) => new {primitiveName}(result)",
            ],
            PrimitiveUnderlyingType.Char =>
            [
                $"char charValue => new {primitiveName}(charValue)",
                $"string stringValue when !string.IsNullOrEmpty(stringValue) && char.TryParse(stringValue, out var charValue) => new {primitiveName}(charValue)",
            ],
            PrimitiveUnderlyingType.DateTime =>
            [
                $"{TypeNames.DateTime} dateOnly => new {primitiveName}(dateOnly)",
                $"{TypeNames.DateTimeOffset} dateTimeOffset => new {primitiveName}(dateTimeOffset.DateTime)",
                $"""string stringValue when !string.IsNullOrEmpty(stringValue) && {TypeNames.DateTime}.TryParseExact(stringValue, "o", {StaticValues.InvariantCulture}, {StaticValues.RoundtripKind}, out var result) => new {primitiveName}(result)""",
            ],
            PrimitiveUnderlyingType.DateTimeOffset =>
            [
                $"{TypeNames.DateTimeOffset} dateTimeOffset => new {primitiveName}(dateTimeOffset)",
                $"""string stringValue when !string.IsNullOrEmpty(stringValue) && {TypeNames.DateTimeOffset}.TryParseExact(stringValue, "o", {StaticValues.InvariantCulture}, {StaticValues.RoundtripKind}, out var result) => new {primitiveName}(result)""",
            ],
            PrimitiveUnderlyingType.DateOnly =>
            [
                $"{TypeNames.DateOnly} dateOnly => new {primitiveName}(dateOnly)",
                $"{TypeNames.DateTime} dateTime => new {primitiveName}({TypeNames.DateOnly}.FromDateTime(dateTime))",
                $"{TypeNames.DateTimeOffset} dateTimeOffset => new {primitiveName}({TypeNames.DateOnly}.FromDateTime(dateTimeOffset.DateTime))",
                $"string stringValue when !string.IsNullOrEmpty(stringValue) && {TypeNames.DateOnly}.TryParse(stringValue, {StaticValues.InvariantCulture}, out var result) => new {primitiveName}(result)",
            ],
            PrimitiveUnderlyingType.TimeOnly =>
            [
                $"{TypeNames.TimeOnly} timeOnly => new {primitiveName}(timeOnly)",
                $"{TypeNames.TimeSpan} timeSpan when timeSpan >= {TypeNames.TimeSpan}.Zero && timeSpan < {TypeNames.TimeSpan}.FromDays(1) => new {primitiveName}({TypeNames.TimeOnly}.FromTimeSpan(timeSpan))",
                $"string stringValue when !string.IsNullOrEmpty(stringValue) && {TypeNames.TimeOnly}.TryParse(stringValue, {StaticValues.InvariantCulture}, out var result) => new {primitiveName}(result)",
            ],
            PrimitiveUnderlyingType.TimeSpan =>
            [
                $"{TypeNames.TimeSpan} timeSpan => new {primitiveName}(timeSpan)",
                $"string stringValue when !string.IsNullOrEmpty(stringValue) && {TypeNames.TimeSpan}.TryParse(stringValue, {StaticValues.InvariantCulture}, out var result) => new {primitiveName}(result)",
            ],
            _ => [$"{data.PrimitiveTypeFriendlyName} primitiveValue => new {primitiveName}(primitiveValue)"],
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
