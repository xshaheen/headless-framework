// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.Generator.Primitives.Extensions;
using Headless.Generator.Primitives.Models;
using Headless.Generator.Primitives.Shared;
using Headless.SourceGenerators;
using Microsoft.CodeAnalysis.CSharp;

namespace Headless.Generator.Primitives.Helpers;

/// <summary>A helper class providing methods for generating code related to Swagger, TypeConverter, JsonConverter, and other operations.</summary>
internal static class MethodGeneratorEmitter
{
    /// <summary>TryCreate,TryCreate with error message methods for the specified type, and ValidateOrThrow.</summary>
    /// <param name="builder">The source code builder.</param>
    /// <param name="data">The generator data containing type information.</param>
    internal static void GenerateMandatoryMethods(this SourceCodeBuilder builder, GeneratorData data)
    {
        builder
            .AppendSummary("Tries to create an instance of AsciiString from the specified value.")
            .AppendParamDescription("value", $"The value to create {data.UnescapedClassName} from")
            .AppendParamDescription(
                "result",
                $"When this method returns, contains the created {data.UnescapedClassName} if the conversion succeeded, or null if the conversion failed."
            )
            .AppendReturnsDescription("true if the conversion succeeded; otherwise, false.");

        var primitiveType = data.WrappedTypeName;

        builder
            .Append("public static bool TryCreate(")
            .Append(primitiveType)
            .Append(" value, [NotNullWhen(true)] out ")
            .Append(data.ClassName)
            .AppendLine("? result)")
            .OpenBracket()
            .Append("return TryCreate(value, out result, out _);")
            .CloseBracket()
            .NewLine();

        builder
            .AppendSummary("Tries to create an instance of AsciiString from the specified value.")
            .AppendParamDescription("value", $"The value to create {data.UnescapedClassName} from")
            .AppendParamDescription(
                "result",
                $"When this method returns, contains the created {data.UnescapedClassName} if the conversion succeeded, or null if the conversion failed."
            )
            .AppendParamDescription(
                "errorMessage",
                "When this method returns, contains the error message if the conversion failed; otherwise, null."
            )
            .AppendReturnsDescription("true if the conversion succeeded; otherwise, false.");

        builder
            .Append("public static bool TryCreate(")
            .Append(primitiveType)
            .Append(" value,[NotNullWhen(true)]  out ")
            .Append(data.ClassName)
            .AppendLine("? result, [NotNullWhen(false)]  out string? errorMessage)")
            .OpenBracket();

        if (data.ParentPrimitives.Count != 0)
        {
            if (data.WrappedTypeIsValueType)
            {
                builder
                    .AppendLine("if (value.Equals(default))")
                    .OpenBracket()
                    .AppendLine("result = null;")
                    .AppendLine("errorMessage = \"The domain value has not been initialized\";")
                    .AppendLine("return false;")
                    .CloseBracket();
            }
            else
            {
                builder
                    .AppendLine("if (value is null)")
                    .OpenBracket()
                    .AppendLine("result = null;")
                    .AppendLine("errorMessage = \"Value cannot be null.\";")
                    .AppendLine("return false;")
                    .CloseBracket();
            }
        }

        if (data.StringLengthAttributeValidation is not null)
        {
            var (minValue, maxValue) = data.StringLengthAttributeValidation.Value;
            var hasMinValue = minValue >= 0;
            var hasMaxValue = maxValue != int.MaxValue;

            if (hasMinValue || hasMaxValue)
            {
                var minValueText = minValue.ToString(CultureInfo.InvariantCulture);
                var maxValueText = maxValue.ToString(CultureInfo.InvariantCulture);

                if (data.ParentPrimitives.Count == 0 && !data.WrappedTypeIsValueType)
                {
                    builder
                        .AppendLine("if (value is null)")
                        .OpenBracket()
                        .AppendLine("result = null;")
                        .AppendLine("errorMessage = \"Value cannot be null.\";")
                        .AppendLine("return false;")
                        .CloseBracket();
                }

                builder
                    .Append("if (value.Length is ")
                    .AppendIf(hasMinValue, $"< {minValueText}")
                    .AppendIf(hasMinValue && hasMaxValue, " or ")
                    .AppendIf(hasMaxValue, $"> {maxValueText}")
                    .AppendLine(")")
                    .OpenBracket()
                    .AppendLine("result = null;")
                    .AppendLine($"errorMessage = \"String length is out of range {minValueText}..{maxValueText}\";")
                    .AppendLine("return false;")
                    .CloseBracket();
            }
        }

        builder
            .AppendLine($"var validationResult = {data.ValidationMethodName}(value);")
            .NewLine()
            .AppendLine("if (!validationResult.IsValid)")
            .OpenBracket()
            .AppendLine("result = null;")
            .AppendLine("errorMessage = validationResult.ErrorMessage;")
            .AppendLine("return false;")
            .CloseBracket()
            .NewLine()
            .AppendLine($"result = new ({data.UnwrapParent("value")}, false);")
            .AppendLine("errorMessage = null;")
            .AppendLine("return true;")
            .CloseBracket()
            .NewLine();

        builder
            .AppendSummary("Validates the specified value and throws an exception if it is not valid.")
            .AppendParamDescription("value", "The value to validate")
            .AppendExceptionDescription("InvalidPrimitiveValueException", "Thrown when the value is not valid.");

        builder.AppendLine($"public void ValidateOrThrow({primitiveType} value)").OpenBracket();

        if (data.StringLengthAttributeValidation is not null)
        {
            var (minValue, maxValue) = data.StringLengthAttributeValidation.Value;
            var hasMinValue = minValue >= 0;
            var hasMaxValue = maxValue != int.MaxValue;

            if (hasMinValue || hasMaxValue)
            {
                var minValueText = minValue.ToString(CultureInfo.InvariantCulture);
                var maxValueText = maxValue.ToString(CultureInfo.InvariantCulture);

                if (!data.WrappedTypeIsValueType)
                {
                    builder
                        .AppendLine("if (value is null)")
                        .OpenBracket()
                        .AppendLine("throw new InvalidPrimitiveValueException(\"Value cannot be null.\", this);")
                        .CloseBracket()
                        .NewLine();
                }

                builder
                    .Append("if (value.Length is ")
                    .AppendIf(hasMinValue, $"< {minValueText}")
                    .AppendIf(hasMinValue && hasMaxValue, " or ")
                    .AppendIf(hasMaxValue, $"> {maxValueText}")
                    .AppendLine(")")
                    .OpenBracket()
                    .AppendLine(
                        $"throw new InvalidPrimitiveValueException(\"String length is out of range {minValueText}..{maxValueText}\", this);"
                    )
                    .CloseBracket()
                    .NewLine();
            }
        }

        builder
            .AppendLine($"var result = {data.ValidationMethodName}(value);")
            .NewLine()
            .AppendLine("if (!result.IsValid)")
            .OpenBracket()
            .AppendLine("throw new InvalidPrimitiveValueException(result.ErrorMessage, this);")
            .CloseBracket()
            .CloseBracket();
    }

    /// <summary>Generates the prefix constant, the factory, and the prefix check of an ID with <c>[IdPrefix]</c>.</summary>
    /// <param name="builder">The source code builder.</param>
    /// <param name="data">The generator data containing type information.</param>
    /// <param name="prefix">The declared prefix.</param>
    internal static void GenerateIdPrefixMembers(this SourceCodeBuilder builder, GeneratorData data, string prefix)
    {
        builder
            .AppendSummary("The prefix every value of this ID starts with.")
            .AppendLine($"public const string Prefix = {SymbolDisplay.FormatLiteral(prefix, quote: true)};")
            .NewLine();

        builder
            .AppendSummary("Creates an ID from the prefix followed by the 32 hexadecimal digits of the GUID.")
            .AppendParamDescription("id", "The GUID that makes the ID unique.")
            .AppendLine(
                $"public static {data.ClassName} New({TypeNames.Guid} id) => new(string.Concat(Prefix, id.ToString(\"N\")));"
            )
            .NewLine();

        if (data.DeclaresValidate)
        {
            builder.AppendSummary("Checks the prefix, then the rules the type declares.");
        }
        else
        {
            builder.AppendInheritDoc();
        }

        var error = SymbolDisplay.FormatLiteral($"Must start with '{prefix}' followed by a value.", quote: true);

        builder
            .AppendLine(
                $"{(data.DeclaresValidate ? "private" : "public")} static PrimitiveValidationResult {data.ValidationMethodName}(string value) =>"
            )
            .AppendIndentation()
            .AppendLine(
                "value is not null && value.Length > Prefix.Length && value.StartsWith(Prefix, global::System.StringComparison.Ordinal)"
            )
            .AppendIndentation()
            .AppendIndentation()
            .AppendLine($"? {(data.DeclaresValidate ? "Validate(value)" : "PrimitiveValidationResult.Ok")}")
            .AppendIndentation()
            .AppendIndentation()
            .AppendLine($": PrimitiveValidationResult.Error({error});")
            .NewLine();
    }

    /// <summary>
    /// Generates the conversions between a primitive and the types it wraps. Every one is explicit: an implicit pair would
    /// let a raw value pass as any primitive, and let two unrelated primitives meet through their shared underlying type.
    /// </summary>
    /// <param name="builder">The SourceCodeBuilder for generating source code.</param>
    /// <param name="data">The GeneratorData for the class.</param>
    internal static void GenerateConversionOperators(this SourceCodeBuilder builder, GeneratorData data)
    {
        var primitiveName = data.ClassName;
        var primitiveTypeIsValueType = data.IsValueType;
        var underlyingFriendlyName = data.PrimitiveTypeFriendlyName;
        var underlyingTypeIsValueType = data.PrimitiveTypeIsValueType;

        // From Underlying to our type
        if (underlyingTypeIsValueType || primitiveTypeIsValueType)
        {
            builder
                .AppendSummary(
                    $"Explicit conversion from <see cref = \"{underlyingFriendlyName}\"/> to <see cref = \"{primitiveName}\"/>"
                )
                .AppendMethodAggressiveInliningAttribute()
                .Append($"public static explicit operator {primitiveName}({underlyingFriendlyName} value)")
                .AppendLine(" => new(value);")
                .NewLine();
        }

        builder
            .AppendSummary(
                $"Explicit conversion from <see cref = \"{underlyingFriendlyName}\"/> (nullable) to <see cref = \"{primitiveName}\"/> (nullable)"
            )
            .AppendMethodAggressiveInliningAttribute()
            .AppendLine("[return: NotNullIfNotNull(nameof(value))]")
            .Append($"public static explicit operator {primitiveName}?({underlyingFriendlyName}? value)")
            .AppendLine($" => value is null ? null : new(value{(underlyingTypeIsValueType ? ".Value" : "")});")
            .NewLine();

        // From our type to underlying type
        if (underlyingTypeIsValueType || primitiveTypeIsValueType)
        {
            builder
                .AppendSummary(
                    $"Explicit conversion from <see cref = \"{primitiveName}\"/> to <see cref = \"{underlyingFriendlyName}\"/>"
                )
                .AppendMethodAggressiveInliningAttribute()
                .Append($"public static explicit operator {underlyingFriendlyName}({primitiveName} value)")
                .AppendLine($" => ({underlyingFriendlyName})value.{data.FieldName};")
                .NewLine();
        }

        builder
            .AppendSummary(
                $"Explicit conversion from <see cref = \"{primitiveName}\"/> (nullable) to <see cref = \"{underlyingFriendlyName}\"/> (nullable)"
            )
            .AppendMethodAggressiveInliningAttribute()
            .AppendLine("[return: NotNullIfNotNull(nameof(value))]")
            .Append($"public static explicit operator {underlyingFriendlyName}?({primitiveName}? value)")
            .AppendLine(
                $" => value is null ? null : ({underlyingFriendlyName}?)value{(primitiveTypeIsValueType ? ".Value" : "")}.{data.FieldName};"
            )
            .NewLine();

        if (data.ParentPrimitives.Count != 0)
        {
            var parent = data.ParentPrimitives[0];
            var parentClassName = data.WrappedTypeName;

            if (primitiveTypeIsValueType)
            {
                builder
                    .AppendSummary(
                        $"Explicit conversion from <see cref = \"{parentClassName}\"/> to <see cref = \"{primitiveName}\"/>"
                    )
                    .AppendMethodAggressiveInliningAttribute()
                    .Append($"public static explicit operator {primitiveName}({parentClassName} value)")
                    .AppendLine($" => new(({underlyingFriendlyName})value);")
                    .NewLine();
            }

            // Unwrap the parent to the stored type explicitly: casting the parent to this type would bind to this
            // operator itself and recurse until the stack overflows.
            builder
                .AppendSummary(
                    $"Explicit conversion from <see cref = \"{parentClassName}\"/> (nullable) to <see cref = \"{primitiveName}\"/> (nullable)"
                )
                .AppendMethodAggressiveInliningAttribute()
                .AppendLine("[return: NotNullIfNotNull(nameof(value))]")
                .Append($"public static explicit operator {primitiveName}?({parentClassName}? value)")
                .AppendLine(
                    $" => value is null ? null : new(({underlyingFriendlyName})value{(parent.IsValueType ? ".Value" : "")});"
                )
                .NewLine();
        }

        if (data.UnderlyingType is PrimitiveUnderlyingType.DateOnly or PrimitiveUnderlyingType.TimeOnly)
        {
            builder
                .AppendSummary(
                    $"Explicit conversion from <see cref = \"{primitiveName}\"/> to <see cref = \"DateTime\"/>"
                )
                .AppendMethodAggressiveInliningAttribute()
                .Append($"public static explicit operator {TypeNames.DateTime}({primitiveName} value)")
                .AppendLine($" => (({underlyingFriendlyName})value.{data.FieldName}).ToDateTime();")
                .NewLine();

            builder
                .AppendSummary(
                    $"Explicit conversion from <see cref = \"DateTime\"/> to <see cref = \"{primitiveName}\"/>"
                )
                .AppendMethodAggressiveInliningAttribute()
                .Append($"public static explicit operator {primitiveName}({TypeNames.DateTime} value)")
                .AppendLine($" => new({data.UnderlyingType}.FromDateTime(value));")
                .NewLine();
        }
    }

    /// <summary>Generates comparison operators (&lt;, &lt;=, &gt;, &gt;=) for the specified type.</summary>
    /// <param name="builder">The source code builder.</param>
    /// <param name="className">The name of the class.</param>
    /// <param name="fieldName">The name of the field to compare.</param>
    internal static void GenerateComparisonCode(this SourceCodeBuilder builder, string className, string fieldName)
    {
        builder
            .AppendInheritDoc()
            .AppendMethodAggressiveInliningAttribute()
            .Append($"public static bool operator <({className} left, {className} right)")
            .AppendLine($" => left.{fieldName} < right.{fieldName};")
            .NewLine();

        builder
            .AppendInheritDoc()
            .AppendMethodAggressiveInliningAttribute()
            .Append($"public static bool operator <=({className} left, {className} right)")
            .AppendLine($" => left.{fieldName} <= right.{fieldName};")
            .NewLine();

        builder
            .AppendInheritDoc()
            .AppendMethodAggressiveInliningAttribute()
            .Append($"public static bool operator >({className} left, {className} right)")
            .AppendLine($" => left.{fieldName} > right.{fieldName};")
            .NewLine();

        builder
            .AppendInheritDoc()
            .AppendMethodAggressiveInliningAttribute()
            .Append($"public static bool operator >=({className} left, {className} right)")
            .AppendLine($" => left.{fieldName} >= right.{fieldName};");
    }

    /// <summary>Generates an addition operator for the specified type.</summary>
    /// <param name="builder">The source code builder.</param>
    /// <param name="className">The name of the class.</param>
    /// <param name="fieldName">The name of the field to perform addition on.</param>
    internal static void GenerateAdditionCode(this SourceCodeBuilder builder, string className, string fieldName)
    {
        builder
            .AppendInheritDoc()
            .AppendMethodAggressiveInliningAttribute()
            .Append($"public static {className} operator +({className} left, {className} right)")
            .AppendLine($" => new(left.{fieldName} + right.{fieldName});");
    }

    /// <summary>Generates a subtraction operator for the specified type.</summary>
    /// <param name="builder">The source code builder.</param>
    /// <param name="className">The name of the class.</param>
    /// <param name="fieldName">The name of the field to perform subtraction on.</param>
    public static void GenerateSubtractionCode(this SourceCodeBuilder builder, string className, string fieldName)
    {
        builder
            .AppendInheritDoc()
            .AppendMethodAggressiveInliningAttribute()
            .Append($"public static {className} operator -({className} left, {className} right)")
            .AppendLine($" => new(left.{fieldName} - right.{fieldName});");
    }

    /// <summary>Generates a division operator for the specified type.</summary>
    /// <param name="builder">The source code builder.</param>
    /// <param name="className">The name of the class.</param>
    /// <param name="fieldName">The name of the field to perform division on.</param>
    public static void GenerateDivisionCode(this SourceCodeBuilder builder, string className, string fieldName)
    {
        builder
            .AppendInheritDoc()
            .AppendMethodAggressiveInliningAttribute()
            .Append($"public static {className} operator /({className} left, {className} right)")
            .AppendLine($" => new(left.{fieldName} / right.{fieldName});");
    }

    /// <summary>Generates a multiplication operator for the specified type.</summary>
    /// <param name="builder">The source code builder.</param>
    /// <param name="className">The name of the class.</param>
    /// <param name="fieldName">The name of the field to perform multiplication on.</param>
    public static void GenerateMultiplyCode(this SourceCodeBuilder builder, string className, string fieldName)
    {
        builder
            .AppendInheritDoc()
            .AppendMethodAggressiveInliningAttribute()
            .Append($"public static {className} operator *({className} left, {className} right)")
            .AppendLine($" => new(left.{fieldName} * right.{fieldName});");
    }

    /// <summary>Generates a modulus operator for the specified type.</summary>
    /// <param name="builder">The source code builder.</param>
    /// <param name="className">The name of the class.</param>
    /// <param name="fieldName">The name of the field to perform modulus on.</param>
    public static void GenerateModulusCode(this SourceCodeBuilder builder, string className, string fieldName)
    {
        builder
            .AppendInheritDoc()
            .AppendMethodAggressiveInliningAttribute()
            .Append($"public static {className} operator %({className} left, {className} right)")
            .AppendLine($" => new(left.{fieldName} % right.{fieldName});");
    }

    /// <summary>Generates string methods</summary>
    /// <param name="builder">The source code builder.</param>
    /// <param name="fieldName">The name of the field or property that guards initialization.</param>
    public static void GenerateStringMethods(this SourceCodeBuilder builder, string fieldName)
    {
        builder
            .AppendSummary("Gets the character at the specified index.")
            .AppendLine("public char this[int i]")
            .OpenBracket()
            .AppendLine($"get => {fieldName}[i];")
            .CloseBracket()
            .NewLine();
        builder
            .AppendSummary("Gets the character at the specified index.")
            .AppendLine("public char this[global::System.Index index]")
            .OpenBracket()
            .AppendLine($"get => {fieldName}[index];")
            .CloseBracket()
            .NewLine();
        builder
            .AppendSummary("Gets the substring by specified range.")
            .AppendLine("public string this[global::System.Range range]")
            .OpenBracket()
            .AppendLine($"get => {fieldName}[range];")
            .CloseBracket()
            .NewLine();
        builder
            .AppendSummary("Gets the number of characters.")
            .AppendSummaryBlock("return", "The number of characters in underlying string value.")
            .AppendLine($"public int Length => {fieldName}.Length;")
            .NewLine();
        builder
            .AppendSummary("Returns a substring of this string.")
            .AppendMethodAggressiveInliningAttribute()
            .AppendLine(
                $"public string Substring(int startIndex, int length) => {fieldName}.Substring(startIndex, length);"
            )
            .NewLine();
        builder
            .AppendSummary("Returns a substring of this string.")
            .AppendMethodAggressiveInliningAttribute()
            .AppendLine($"public string Substring(int startIndex) => {fieldName}.Substring(startIndex);")
            .NewLine();
        builder
            .AppendSummary("Returns the entire string as an array of characters.")
            .AppendMethodAggressiveInliningAttribute()
            .AppendLine($"public char[] ToCharArray() => {fieldName}.ToCharArray();");
    }

    /// <summary>Generates methods required for implementing ISpanFormattable for the specified type.</summary>
    /// <param name="builder">The source code builder.</param>
    /// <param name="data">The <see cref="GeneratorData"/> object containing information about the data type.</param>
    public static void GenerateSpanFormattable(this SourceCodeBuilder builder, GeneratorData data)
    {
        var syntaxAttribute = data.UnderlyingType.GetStringSyntaxAttribute();

        builder
            .AppendInheritDoc()
            .AppendMethodAggressiveInliningAttribute()
            .AppendLine(
                $"public string ToString({syntaxAttribute}string? format, {TypeNames.IFormatProvider}? formatProvider) => {data.FieldName}.ToString(format, formatProvider);"
            )
            .NewLine();

        builder
            .AppendInheritDoc()
            .AppendMethodAggressiveInliningAttribute()
            .AppendLine(
                $"public bool TryFormat({TypeNames.Span}<char> destination, out int charsWritten, {syntaxAttribute}{TypeNames.ReadOnlySpan}<char> format, {TypeNames.IFormatProvider}? provider)"
            )
            .OpenBracket()
            .Append($"return (({TypeNames.ISpanFormattable})")
            .Append(data.FieldName)
            .AppendLine(").TryFormat(destination, out charsWritten, format, provider);")
            .CloseBracket();
    }

    /// <summary>Generates a method for formatting to UTF-8 if the condition NET8_0_OR_GREATER is met.</summary>
    /// <param name="builder">The <see cref="SourceCodeBuilder"/> used to build the source code.</param>
    /// <param name="data">The <see cref="GeneratorData"/> object containing information about the data type.</param>
    internal static void GenerateUtf8Formattable(this SourceCodeBuilder builder, GeneratorData data)
    {
        var syntaxAttribute = data.UnderlyingType.GetStringSyntaxAttribute();

        builder
            .AppendPreProcessorDirective("if NET8_0_OR_GREATER")
            .AppendInheritDoc($"{TypeNames.IUtf8SpanFormattable}.TryFormat")
            .AppendMethodAggressiveInliningAttribute()
            .AppendLine(
                $"public bool TryFormat({TypeNames.Span}<byte> utf8Destination, out int bytesWritten, {syntaxAttribute}{TypeNames.ReadOnlySpan}<char> format, {TypeNames.IFormatProvider}? provider)"
            )
            .OpenBracket()
            .Append($"return (({TypeNames.IUtf8SpanFormattable})")
            .Append(data.FieldName)
            .AppendLine(").TryFormat(utf8Destination, out bytesWritten, format, provider);")
            .CloseBracket()
            .AppendPreProcessorDirective("endif");
    }

    /// <summary>Generates Parse and TryParse methods for the specified type.</summary>
    /// <param name="builder">The <see cref="SourceCodeBuilder"/> used to build the source code.</param>
    /// <param name="data">The <see cref="GeneratorData"/> object containing information about the data type.</param>
    /// <remarks>This method generates parsing methods based on the provided data type and serialization format.</remarks>
    public static void GenerateParsable(this SourceCodeBuilder builder, GeneratorData data)
    {
        var underlyingType = data.WrappedTypeName;

        var dataClassName = data.ClassName;
        var isString = data.IsPrimitiveUnderlyingTypString();
        var isChar = data.IsPrimitiveUnderlyingTypeChar();
        var isBool = data.IsPrimitiveUnderlyingTypeBool();

        #region T Parse(ReadOnlySpan<char> s, IFormatProvider? provider)

        builder
            .AppendInheritDoc()
            .AppendMethodAggressiveInliningAttribute()
            .Append(
                $"public static {dataClassName} Parse({TypeNames.ReadOnlySpan}<char> s, {TypeNames.IFormatProvider}? provider) => "
            );

        if (isString)
        {
            builder.AppendLine("new(s.ToString());");
        }
        else if (isChar)
        {
            // char has no span overload of Parse or TryParse; a char is exactly one UTF-16 code unit.
            builder.AppendLine(
                "new(s.Length == 1 ? s[0] : throw new global::System.FormatException(\"String must be exactly one character long.\"));"
            );
        }
        else if (isBool)
        {
            builder.AppendLine("new(bool.Parse(s));");
        }
        else
        {
            var parsed = data.SerializationFormat is null
                ? data.UnwrapParent($"{underlyingType}.Parse(s, provider)")
                : data.ParseExact("s", "provider");

            builder.AppendLine($"new({parsed});");
        }

        #endregion

        builder.NewLine();

        #region T Parse(string s, IFormatProvider? provider)

        // A string-backed primitive already owns a string, so use it directly instead of copying it through a span.
        builder
            .AppendInheritDoc()
            .AppendMethodAggressiveInliningAttribute()
            .AppendLine(
                isString
                    ? $"public static {dataClassName} Parse(string s, {TypeNames.IFormatProvider}? provider) => s is null ? throw new global::System.ArgumentNullException(nameof(s)) : new(s);"
                    : $"public static {dataClassName} Parse(string s, {TypeNames.IFormatProvider}? provider) => Parse(s.AsSpan(), provider);"
            );

        #endregion

        builder.NewLine();

        #region bool TryParse(ReadOnlySpan<char> s, IFormatProvider? provider, out T result)

        builder
            .AppendInheritDoc()
            .AppendLine(
                $"public static bool TryParse({TypeNames.ReadOnlySpan}<char> s, {TypeNames.IFormatProvider}? provider, [MaybeNullWhen(false)] out {dataClassName} result)"
            )
            .OpenBracket();

        if (isString)
        {
            _AppendTryCreateResult(builder, data, "s.ToString()");
        }
        else
        {
            var parsedValue = "value";

            if (isChar)
            {
                builder.AppendLine("var value = s.Length == 1 ? s[0] : default;");
                builder.AppendLine("if (s.Length != 1)");
            }
            else if (isBool)
            {
                builder.AppendLine("if (!bool.TryParse(s, out var value))");
            }
            else if (data.SerializationFormat is null)
            {
                builder.AppendLine($"if (!{underlyingType}.TryParse(s, provider, out var value))");
            }
            else
            {
                parsedValue = _AppendTryParseExactCondition(builder, data);
            }

            builder.OpenBracket().AppendLine("result = default;").AppendLine("return false;").CloseBracket().NewLine();
            _AppendTryCreateResult(builder, data, parsedValue);
        }

        builder.CloseBracket();

        #endregion

        builder.NewLine();

        #region bool TryParse(string? s, IFormatProvider? provider, out T result)

        if (isString)
        {
            // Mirrors the span overload without copying the string the caller already owns.
            builder
                .AppendInheritDoc()
                .AppendLine(
                    $"public static bool TryParse([NotNullWhen(true)] string? s, {TypeNames.IFormatProvider}? provider, [MaybeNullWhen(false)] out {dataClassName} result)"
                )
                .OpenBracket()
                .AppendLine("if (s is null)")
                .OpenBracket()
                .AppendLine("result = default;")
                .AppendLine("return false;")
                .CloseBracket()
                .NewLine();

            _AppendTryCreateResult(builder, data, "s");
            builder.CloseBracket();
        }
        else
        {
            builder
                .AppendInheritDoc()
                .AppendLine(
                    $"public static bool TryParse([NotNullWhen(true)] string? s, {TypeNames.IFormatProvider}? provider, [MaybeNullWhen(false)] out {dataClassName} result) => TryParse(s is null ? [] : s.AsSpan(), provider, out result);"
                );
        }

        #endregion
    }

    /// <summary>
    /// Appends the condition that is true when the text does not match the serialization format or a wrapped primitive
    /// refuses the value, and returns the expression of the value to create the primitive from.
    /// </summary>
    private static string _AppendTryParseExactCondition(SourceCodeBuilder builder, GeneratorData data)
    {
        builder.Append(
            $"if (!{data.PrimitiveTypeFriendlyName}.TryParseExact(s, {data.SerializationFormatLiteral}, provider, {data.ParseStyles}, out var value)"
        );

        var parsedValue = "value";

        // The innermost wrapped primitive is last and takes the stored value; each one outside it takes the one before.
        // TryCreate keeps TryParse from throwing where the wrapped primitive's constructor would. Only the direct
        // parent's namespace is imported, so each is named in full.
        for (var i = data.ParentPrimitives.Count - 1; i >= 0; i--)
        {
            var parent = data.ParentPrimitives[i];
            var parentName = parent.Namespace.Length == 0 ? parent.Name : $"{parent.Namespace}.{parent.Name}";
            var index = i.ToString(CultureInfo.InvariantCulture);

            builder.Append($" || !global::{parentName}.TryCreate({parsedValue}, out var parent{index})");
            parsedValue = parent.IsValueType ? $"parent{index}.Value" : $"parent{index}";
        }

        builder.AppendLine(")");

        return parsedValue;
    }

    private static void _AppendTryCreateResult(SourceCodeBuilder builder, GeneratorData data, string valueName)
    {
        if (!data.IsValueType)
        {
            builder.AppendLine($"return {data.ClassName}.TryCreate({valueName}, out result);");
            return;
        }

        builder
            .AppendLine($"if (TryCreate({valueName}, out var created))")
            .OpenBracket()
            .AppendLine("result = created.Value;")
            .AppendLine("return true;")
            .CloseBracket()
            .NewLine()
            .AppendLine("result = default;")
            .AppendLine("return false;");
    }

    /// <summary>Generates code for implementing the IComparable interface for the specified type.</summary>
    /// <param name="builder">The source code builder.</param>
    /// <param name="data">The generator data.</param>
    internal static void GenerateComparableCode(this SourceCodeBuilder builder, GeneratorData data)
    {
        var className = data.ClassName;
        var isValueType = data.IsValueType;

        builder
            .AppendInheritDoc()
            .AppendLine("public int CompareTo(object? obj)")
            .OpenBracket()
            .AppendLine("return obj switch")
            .OpenBracket()
            .AppendLine("null => 1,")
            .AppendLine($"{className} c => CompareTo(c),")
            .AppendLine(
                $"_ => throw new global::System.ArgumentException(\"Object is not a {data.UnescapedClassName}\", nameof(obj)),"
            )
            .CloseExpressionBracket()
            .CloseBracket();

        var nullable = isValueType ? "" : "?";

        builder
            .NewLine()
            .AppendInheritDoc()
            .AppendLine($"public int CompareTo({className}{nullable} other)")
            .OpenBracket();

        if (!isValueType)
        {
            builder.AppendLine("if (other is null)").OpenBracket().AppendLine("return 1;").CloseBracket().NewLine();
        }

        builder
            // Two uninitialized values compare equal (0); an uninitialized value sorts before any
            // initialized one. Keeps CompareTo consistent with Equals/GetHashCode.
            .AppendLine("if (!_isInitialized)")
            .OpenBracket()
            .AppendLine("return other._isInitialized ? -1 : 0;")
            .CloseBracket()
            .NewLine()
            .AppendLine("if (!other._isInitialized)")
            .OpenBracket()
            .AppendLine("return 1;")
            .CloseBracket()
            .NewLine()
            .AppendLine(
                data.UnderlyingType == PrimitiveUnderlyingType.String
                    ? $"return string.Compare(_value, other._value, {StaticValues.OrdinalStringComparison});"
                    : "return _value.CompareTo(other._value);"
            )
            .CloseBracket();
    }

    /// <summary>Generates equality and inequality operators for the specified type.</summary>
    /// <param name="builder">The source code builder.</param>
    /// <param name="className">The name of the class.</param>
    /// <param name="isValueType">A flag indicating if the type is a value type.</param>
    /// <param name="isRecord">A flag indicating if the type is a record or record struct.</param>
    /// <param name="isSealed">A flag indicating if the type is sealed.</param>
    public static void GenerateEquatableOperators(
        this SourceCodeBuilder builder,
        string className,
        bool isValueType,
        bool isRecord = false,
        bool isSealed = true
    )
    {
        if (!isRecord)
        {
            builder
                .AppendInheritDoc()
                .AppendMethodAggressiveInliningAttribute()
                .AppendLine($"public override bool Equals(object? obj) => obj is {className} other && Equals(other);")
                .NewLine();
        }

        var nullable = isValueType ? "" : "?";
        var equalsModifiers = isRecord && !isValueType && !isSealed ? "public virtual" : "public";

        builder
            .AppendInheritDoc()
            .AppendMethodAggressiveInliningAttribute()
            .AppendLine($"{equalsModifiers} bool Equals({className}{nullable} other)")
            .OpenBracket();

        if (!isValueType)
        {
            builder.AppendLine("if (other is null)").OpenBracket().AppendLine("return false;").CloseBracket().NewLine();
        }

        builder
            // Two uninitialized values are equal (keeps reflexivity for default(T)); exactly one
            // uninitialized value is never equal to an initialized one.
            .AppendLine("if (!_isInitialized || !other._isInitialized)")
            .OpenBracket()
            .AppendLine("return _isInitialized == other._isInitialized;")
            .CloseBracket()
            .NewLine()
            .AppendLine("return _value.Equals(other._value);")
            .CloseBracket();

        if (isRecord)
        {
            return;
        }

        builder.NewLine();

        builder
            .AppendMethodAggressiveInliningAttribute()
            .Append($"public static bool operator ==({className}{nullable} left, {className}{nullable} right)");

        if (isValueType)
        {
            builder.AppendLine(" => left.Equals(right);");
        }
        else
        {
            builder.NewLine();

            builder
                .OpenBracket()
                .AppendLine("if (ReferenceEquals(left, right))")
                .AppendIndentation()
                .AppendLine("return true;")
                .AppendLine("if (left is null || right is null)")
                .AppendIndentation()
                .AppendLine("return false;")
                .AppendLine("return left.Equals(right);")
                .CloseBracket()
                .NewLine();
        }

        builder.NewLine();

        builder
            .AppendMethodAggressiveInliningAttribute()
            .AppendLine(
                $"public static bool operator !=({className}{nullable} left, {className}{nullable} right) => !(left == right);"
            );
    }

    /// <summary>Generates the necessary methods for implementing the IXmlSerializable interface.</summary>
    /// <param name="builder">The source code builder.</param>
    /// <param name="data">The generator data.</param>
    public static void GenerateIXmlSerializableMethods(this SourceCodeBuilder builder, GeneratorData data)
    {
        builder.AppendInheritDoc();
        builder.AppendLine("public global::System.Xml.Schema.XmlSchema? GetSchema() => null;").NewLine();

        var readValue = data switch
        {
            { SerializationFormat: not null } => data.ParseExact(
                "reader.ReadElementContentAsString()",
                StaticValues.InvariantCulture
            ),
            { PrimitiveTypeFriendlyName: "string" } => "reader.ReadElementContentAsString()",
            { PrimitiveTypeFriendlyName: "bool" } => "reader.ReadElementContentAsBoolean()",
            _ => $"reader.ReadElementContentAs<{data.PrimitiveTypeFriendlyName}>()",
        };

        builder.AppendInheritDoc();

        builder
            .AppendLine($"void {TypeNames.IXmlSerializable}.ReadXml(global::System.Xml.XmlReader reader)")
            .OpenBracket()
            .AppendLine("if (_isInitialized)")
            .OpenBracket()
            .AppendLine(
                "throw new global::System.InvalidOperationException(\"The domain value has already been initialized.\");"
            )
            .CloseBracket()
            .NewLine()
            .AppendLine($"var value = {readValue};")
            .AppendLine($"ValidateOrThrow({data.WrapInParent("value")});")
            .AppendLine("global::System.Runtime.CompilerServices.Unsafe.AsRef(in _value) = value;")
            .AppendLine("global::System.Runtime.CompilerServices.Unsafe.AsRef(in _isInitialized) = true;")
            .CloseBracket()
            .NewLine();

        builder.AppendInheritDoc();

        if (string.Equals(data.PrimitiveTypeFriendlyName, "string", StringComparison.Ordinal))
        {
            builder.AppendLine(
                $"public void WriteXml(global::System.Xml.XmlWriter writer) => writer.WriteString({data.FieldName});"
            );
        }
        else if (data.SerializationFormat is null)
        {
            builder.AppendLine(
                $"public void WriteXml(global::System.Xml.XmlWriter writer) => writer.WriteValue((({data.PrimitiveTypeFriendlyName}){data.FieldName}).ToXmlString());"
            );
        }
        else
        {
            builder.AppendLine(
                $"public void WriteXml(global::System.Xml.XmlWriter writer) => writer.WriteString({data.FieldName}.ToString({data.SerializationFormatLiteral}, {StaticValues.InvariantCulture}));"
            );
        }
    }

    /// <summary>Generates IConvertible interface methods for the specified type.</summary>
    /// <param name="builder">The source code builder.</param>
    /// <param name="data">The generator data containing type information.</param>
    internal static void GenerateConvertibles(this SourceCodeBuilder builder, GeneratorData data)
    {
        var fieldName = $"({data.UnderlyingType}){data.FieldName}";

        if (data.UnderlyingType is PrimitiveUnderlyingType.DateOnly or PrimitiveUnderlyingType.TimeOnly)
        {
            fieldName = '(' + fieldName + ").ToDateTime()";
        }

        builder.AppendInheritDoc();
        builder.AppendMethodAggressiveInliningAttribute();

        builder
            .Append($"{TypeNames.TypeCode} {TypeNames.IConvertible}.GetTypeCode()")
            .AppendLine($" => (({TypeNames.IConvertible}){fieldName}).GetTypeCode();")
            .NewLine();

        builder.AppendInheritDoc();

        builder
            .Append($"bool {TypeNames.IConvertible}.ToBoolean({TypeNames.IFormatProvider}? provider)")
            .AppendLine($" => (({TypeNames.IConvertible}){fieldName}).ToBoolean(provider);")
            .NewLine();

        builder.AppendInheritDoc();

        builder
            .Append($"byte {TypeNames.IConvertible}.ToByte({TypeNames.IFormatProvider}? provider)")
            .AppendLine($" => (({TypeNames.IConvertible}){fieldName}).ToByte(provider);")
            .NewLine();

        builder.AppendInheritDoc();

        builder
            .Append($"char {TypeNames.IConvertible}.ToChar({TypeNames.IFormatProvider}? provider)")
            .AppendLine($" => (({TypeNames.IConvertible}){fieldName}).ToChar(provider);")
            .NewLine();

        builder.AppendInheritDoc();

        builder
            .Append($"{TypeNames.DateTime} {TypeNames.IConvertible}.ToDateTime({TypeNames.IFormatProvider}? provider)")
            .AppendLine($" => (({TypeNames.IConvertible}){fieldName}).ToDateTime(provider);")
            .NewLine();

        builder.AppendInheritDoc();

        builder
            .Append($"decimal {TypeNames.IConvertible}.ToDecimal({TypeNames.IFormatProvider}? provider)")
            .AppendLine($" => (({TypeNames.IConvertible}){fieldName}).ToDecimal(provider);")
            .NewLine();

        builder.AppendInheritDoc();

        builder
            .Append($"double {TypeNames.IConvertible}.ToDouble({TypeNames.IFormatProvider}? provider)")
            .AppendLine($" => (({TypeNames.IConvertible}){fieldName}).ToDouble(provider);")
            .NewLine();

        builder.AppendInheritDoc();

        builder
            .Append($"short {TypeNames.IConvertible}.ToInt16({TypeNames.IFormatProvider}? provider)")
            .AppendLine($" => (({TypeNames.IConvertible}){fieldName}).ToInt16(provider);")
            .NewLine();

        builder.AppendInheritDoc();

        builder
            .Append($"int {TypeNames.IConvertible}.ToInt32({TypeNames.IFormatProvider}? provider)")
            .AppendLine($" => (({TypeNames.IConvertible}){fieldName}).ToInt32(provider);")
            .NewLine();

        builder.AppendInheritDoc();

        builder
            .Append($"long {TypeNames.IConvertible}.ToInt64({TypeNames.IFormatProvider}? provider)")
            .AppendLine($" => (({TypeNames.IConvertible}){fieldName}).ToInt64(provider);")
            .NewLine();

        builder.AppendInheritDoc();

        builder
            .Append($"sbyte {TypeNames.IConvertible}.ToSByte({TypeNames.IFormatProvider}? provider)")
            .AppendLine($" => (({TypeNames.IConvertible}){fieldName}).ToSByte(provider);")
            .NewLine();

        builder.AppendInheritDoc();

        builder
            .Append($"float {TypeNames.IConvertible}.ToSingle({TypeNames.IFormatProvider}? provider)")
            .AppendLine($" => (({TypeNames.IConvertible}){fieldName}).ToSingle(provider);")
            .NewLine();

        builder.AppendInheritDoc();

        builder
            .Append($"string {TypeNames.IConvertible}.ToString({TypeNames.IFormatProvider}? provider)")
            .AppendLine($" => (({TypeNames.IConvertible}){fieldName}).ToString(provider);")
            .NewLine();

        builder.AppendInheritDoc();

        builder
            .Append(
                $"object {TypeNames.IConvertible}.ToType(global::System.Type conversionType, {TypeNames.IFormatProvider}? provider)"
            )
            .AppendLine($" => (({TypeNames.IConvertible}){fieldName}).ToType(conversionType, provider);")
            .NewLine();

        builder.AppendInheritDoc();

        builder
            .Append($"ushort {TypeNames.IConvertible}.ToUInt16({TypeNames.IFormatProvider}? provider)")
            .AppendLine($" => (({TypeNames.IConvertible}){fieldName}).ToUInt16(provider);")
            .NewLine();

        builder.AppendInheritDoc();

        builder
            .Append($"uint {TypeNames.IConvertible}.ToUInt32({TypeNames.IFormatProvider}? provider)")
            .AppendLine($" => (({TypeNames.IConvertible}){fieldName}).ToUInt32(provider);")
            .NewLine();

        builder.AppendInheritDoc();

        builder
            .Append($"ulong {TypeNames.IConvertible}.ToUInt64({TypeNames.IFormatProvider}? provider)")
            .AppendLine($" => (({TypeNames.IConvertible}){fieldName}).ToUInt64(provider);");
    }
}
