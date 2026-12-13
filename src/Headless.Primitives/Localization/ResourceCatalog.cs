// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using Headless.Checks;

namespace Headless.Primitives;

/// <summary>Identifies whether a resource catalog entry is an error code or a success/status message code.</summary>
[PublicAPI]
public enum ResourceCatalogKind
{
    /// <summary>An error code emitted in <see cref="ErrorDescriptor"/> and problem-details responses.</summary>
    Error = 0,

    /// <summary>A message code emitted in <see cref="MessageDescriptor"/> and message envelopes.</summary>
    Message = 1,
}

/// <summary>One code entry declared by a generated resource catalog.</summary>
/// <param name="Code">The wire code, such as <c>order:already_cancelled</c>.</param>
/// <param name="Kind">Whether this code is an error code or a message code.</param>
/// <param name="Package">The name of the assembly that declares the code.</param>
/// <param name="TypeName">The full name of the declaring <c>Codes</c> class, nested classes joined with <c>.</c>.</param>
/// <param name="Name">The constant name inside <paramref name="TypeName"/>.</param>
/// <param name="Group">
/// The group a client names the constant under: the catalog class and its nested groups, without the namespace or the
/// <c>Codes</c> class, such as <c>OrderErrors</c> or <c>OrderErrors.Payment</c>.
/// </param>
[PublicAPI]
public sealed record ResourceCatalogEntry(
    string Code,
    ResourceCatalogKind Kind,
    string Package,
    string TypeName,
    string Name,
    string Group
)
{
    /// <summary>The declaring class and constant name, formatted as <c>{TypeName}.{Name}</c>.</summary>
    public string QualifiedName => $"{TypeName}.{Name}";
}

/// <summary>
/// Exposes the error and message codes compiled into an assembly by <c>Headless.Generator.Resources</c>,
/// enabling zero-reflection wire-contract discovery.
/// </summary>
[PublicAPI]
public interface IResourceCatalog
{
    /// <summary>Every error and message code entry generated in the assembly.</summary>
    IReadOnlyList<ResourceCatalogEntry> Entries { get; }
}

/// <summary>
/// Registers a generated <see cref="IResourceCatalog"/> implementation at the assembly level so
/// <c>HeadlessWireContract</c> can read generated error and message codes without scanning exported types.
/// </summary>
[PublicAPI]
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
public sealed class ResourceCatalogAttribute(
    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] Type catalogType
) : Attribute
{
    /// <summary>The generated type implementing <see cref="IResourceCatalog"/>.</summary>
    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)]
    public Type CatalogType { get; } = _Validate(catalogType);

    /// <summary>Instantiates the registered <see cref="IResourceCatalog"/>.</summary>
    public IResourceCatalog CreateCatalog() => (IResourceCatalog)Activator.CreateInstance(CatalogType)!;

    private static Type _Validate(Type catalogType)
    {
        Argument.IsNotNull(catalogType);

        if (!typeof(IResourceCatalog).IsAssignableFrom(catalogType) || catalogType.IsAbstract)
        {
            throw new ArgumentException(
                $"'{catalogType.FullName}' must be a non-abstract type implementing {nameof(IResourceCatalog)}.",
                nameof(catalogType)
            );
        }

        return catalogType;
    }
}

/// <summary>
/// Marks a <see langword="partial"/> class for <c>Headless.Generator.Resources</c> to generate an
/// <c>IErrorDescriptionLocalizer</c> implementation backed by the assembly's generated error catalogs.
/// </summary>
/// <remarks>
/// Secondary opt-in mechanism intended for overriding external or framework error codes at the HTTP
/// <c>ProblemDetails</c> edge. Primary application localization should call the generated <c>*Errors</c>,
/// <c>*Messages</c>, and <c>*Text</c> catalogs directly.
/// </remarks>
[PublicAPI]
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class GenerateErrorLocalizerAttribute : Attribute
{
    /// <summary>
    /// Generates an <c>IErrorDescriptionLocalizer</c> covering all generated error catalogs in the assembly, or
    /// only the specified <paramref name="catalogTypes"/> when provided.
    /// </summary>
    /// <param name="catalogTypes">
    /// Optional generated <c>*Errors</c> catalog classes to include. Leave empty to include every generated error
    /// catalog in the assembly.
    /// </param>
    public GenerateErrorLocalizerAttribute(params Type[] catalogTypes)
    {
        Argument.IsNotNull(catalogTypes);
        CatalogTypes = catalogTypes;
    }

    /// <summary>
    /// The generated <c>*Errors</c> catalog classes to include, or empty to include all generated error catalogs in
    /// the assembly.
    /// </summary>
    public IReadOnlyList<Type> CatalogTypes { get; }
}
