// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Generator.Primitives.Models;
using Headless.Generator.Primitives.Shared;
using Headless.SourceGenerators;
using Microsoft.CodeAnalysis;

namespace Headless.Generator.Primitives.Helpers;

internal static class TypeConverterSourceFilesGeneratorEmitter
{
    /// <summary>Generates code for a TypeConverter for the specified type.</summary>
    /// <param name="context">The source production context.</param>
    /// <param name="data">The generator data containing type information.</param>
    internal static void AddTypeConverter(this SourceProductionContext context, GeneratorData data)
    {
        var friendlyName = data.UnderlyingType.ToString();
        var builder = new SourceCodeBuilder();

        builder.AppendSourceHeader("Primitives Generator");

        builder.AppendUsings([
            "System",
            "System.ComponentModel",
            "System.Globalization",
            AbstractionConstants.Namespace,
        ]);

        var primitiveName = $"global::{data.FullyQualifiedName}";

        builder.AppendNamespace(data.ConvertersNamespace);
        builder.AppendSummary($"TypeConverter for <see cref = \"{primitiveName}\"/>");

        builder.AppendClass(
            isRecord: false,
            $"{data.ConverterAccessibility} sealed",
            CreateClassName(data.UnescapedClassName),
            $"{friendlyName}Converter"
        );

        builder
            .AppendInheritDoc()
            .AppendLine(
                $"public override object? ConvertFrom(ITypeDescriptorContext? context, {TypeNames.CultureInfo}? culture, object value)"
            )
            .OpenBracket();

        if (data.SerializationFormat is not null)
        {
            builder
                .AppendLine("if (value is string s)")
                .OpenBracket()
                .AppendLine("try")
                .OpenBracket()
                .Append("return ")
                .Append(primitiveName)
                .AppendLine(".Parse(s, culture);")
                .CloseBracket()
                .AppendLine("catch (InvalidPrimitiveValueException ex)")
                .OpenBracket()
                .AppendLine(
                    $"throw new global::System.FormatException(\"Cannot parse {data.UnescapedClassName}\", ex);"
                )
                .CloseBracket()
                .CloseBracket()
                .NewLine();
        }

        builder
            .AppendLine("var result = base.ConvertFrom(context, culture, value);")
            .NewLine()
            .AppendLine("if (result is null)")
            .OpenBracket()
            .AppendLine("return null;")
            .CloseBracket()
            .NewLine()
            .AppendLine($"if (result is {primitiveName})")
            .OpenBracket()
            .AppendLine("return result;")
            .CloseBracket()
            .NewLine()
            .AppendLine("try")
            .OpenBracket()
            .AppendLine($"return new {primitiveName}(({data.PrimitiveTypeFriendlyName})result);")
            .CloseBracket()
            .AppendLine("catch (InvalidPrimitiveValueException ex)")
            .OpenBracket()
            .AppendLine($"throw new global::System.FormatException(\"Cannot parse {data.UnescapedClassName}\", ex);")
            .CloseBracket()
            .CloseBracket()
            .NewLine();

        builder
            .AppendInheritDoc()
            .AppendLine(
                $"public override object? ConvertTo(ITypeDescriptorContext? context, {TypeNames.CultureInfo}? culture, object? value, global::System.Type destinationType)"
            )
            .OpenBracket()
            .AppendLine($"if (value is {primitiveName} primitive)")
            .OpenBracket();

        if (data.SerializationFormat is not null)
        {
            builder
                .AppendLine("if (destinationType == typeof(string))")
                .OpenBracket()
                .AppendLine($"return primitive.ToString({data.SerializationFormatLiteral}, culture);")
                .CloseBracket()
                .NewLine();
        }

        builder
            .AppendLine(
                $"return base.ConvertTo(context, culture, ({data.PrimitiveTypeFriendlyName})primitive, destinationType);"
            )
            .CloseBracket()
            .NewLine()
            .AppendLine("return base.ConvertTo(context, culture, value, destinationType);")
            .CloseBracket()
            .CloseBracket();

        context.AddSource(
            GeneratorData.HintName($"{data.ConvertersNamespace}.{CreateClassName(data.UnescapedClassName)}"),
            builder.ToString()
        );
    }

    public static string CreateClassName(string className)
    {
        return $"{className}TypeConverter";
    }
}
