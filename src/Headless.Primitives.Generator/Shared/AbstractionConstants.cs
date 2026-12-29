// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Primitives.Generator.Helpers;

internal static class AbstractionConstants
{
    internal const string Interface = "IPrimitive";
    internal const string NamespacePart1 = "Headless";
    internal const string NamespacePart2 = "Primitives";
    internal const string NamespacePart3 = "Generator";
    internal const string Namespace = $"{NamespacePart1}.{NamespacePart2}.{NamespacePart3}";

    internal const string SerializationFormatAttribute = "SerializationFormatAttribute";
    internal const string SupportedOperationsAttribute = "SupportedOperationsAttribute";
    internal const string PrimitiveLengthAttribute = "PrimitiveLengthAttribute";
    internal const string IdPrefixAttribute = "IdPrefixAttribute";

    internal const string PrimitiveAssemblyAttribute = "PrimitiveAssemblyAttribute";
    internal const string PrimitiveAssemblyAttributeFullName = $"{Namespace}.{PrimitiveAssemblyAttribute}";
}
