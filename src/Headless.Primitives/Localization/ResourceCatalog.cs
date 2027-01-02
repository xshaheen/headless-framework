// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using Headless.Checks;

namespace Headless.Primitives;

/// <summary>Identifies whether a resource catalog entry is an error code or a success/status message code.</summary>
public enum ResourceCatalogKind
{
    /// <summary>An error code carried by an <see cref="Error"/> and problem-details responses.</summary>
    Error = 0,

    /// <summary>A message code emitted in <see cref="MessageDescriptor"/> and message envelopes.</summary>
    Message = 1,
}

/// <summary>
/// The kind a catalog gives an error code, <c>errors.&lt;kind&gt;.&lt;name&gt;</c>. It is the <see cref="Error"/> type
/// the code is created with.
/// </summary>
public enum ResourceCatalogErrorKind
{
    /// <summary>An <see cref="InvalidRequestError"/>.</summary>
    InvalidRequest = 0,

    /// <summary>A <see cref="ValidationError"/>.</summary>
    Validation = 1,

    /// <summary>An <see cref="UnauthenticatedError"/>.</summary>
    Unauthenticated = 2,

    /// <summary>A <see cref="ForbiddenError"/>.</summary>
    Forbidden = 3,

    /// <summary>A <see cref="NotFoundError"/>.</summary>
    NotFound = 4,

    /// <summary>A <see cref="ConflictError"/>.</summary>
    Conflict = 5,

    /// <summary>A <see cref="PreconditionFailedError"/>.</summary>
    PreconditionFailed = 6,

    /// <summary>A <see cref="RateLimitedError"/>.</summary>
    RateLimited = 7,

    /// <summary>An <see cref="UnavailableError"/>.</summary>
    Unavailable = 8,
}

#pragma warning disable CA1720 // Enum members directly name the declared wire scalar types in resource catalogs.
/// <summary>The declared wire scalar type of an error parameter in a generated resource catalog.</summary>
public enum ResourceCatalogParamType
{
    /// <summary>A JSON string (<see langword="string"/>).</summary>
    String = 0,

    /// <summary>A JSON boolean (<see langword="bool"/>).</summary>
    Bool = 1,

    /// <summary>A 32-bit signed integer (<see langword="int"/>).</summary>
    Int = 2,

    /// <summary>A 64-bit signed integer (<see langword="long"/>).</summary>
    Long = 3,

    /// <summary>A base-10 floating-point number (<see langword="decimal"/>).</summary>
    Decimal = 4,

    /// <summary>A 64-bit binary floating-point number (<see langword="double"/>).</summary>
    Double = 5,

    /// <summary>A UUID string (<see cref="Guid"/>).</summary>
    Guid = 6,

    /// <summary>An ISO-8601 calendar date string (<see cref="DateOnly"/>).</summary>
    DateOnly = 7,

    /// <summary>An ISO-8601 timestamp with offset (<see cref="DateTimeOffset"/>).</summary>
    DateTimeOffset = 8,

    /// <summary>A .NET duration string (<see cref="TimeSpan"/>).</summary>
    TimeSpan = 9,

    /// <summary>An unconstrained JSON value (<c>any</c>).</summary>
    Any = 10,
}
#pragma warning restore CA1720

/// <summary>One declared error parameter captured into <see cref="Error.Params"/> by a generated resource catalog.</summary>
/// <param name="Name">The camelCase wire key in <see cref="Error.Params"/>.</param>
/// <param name="Type">The declared scalar type of the parameter.</param>
/// <param name="IsNullable">Whether the parameter admits <see langword="null"/> on the wire.</param>
public sealed record ResourceCatalogParam(string Name, ResourceCatalogParamType Type, bool IsNullable = false);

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
/// <param name="Params">
/// The error parameters captured into <see cref="Error.Params"/>: empty when the entry declares none, or
/// <see langword="null"/> when unknown (a hand-written catalog that leaves them out) or for a message entry.
/// </param>
/// <param name="Description">
/// Optional human-readable description declared in the neutral catalog's <c>@&lt;key&gt;.description</c> metadata,
/// published into generated XML docs and OpenAPI wire-contract tables.
/// </param>
/// <param name="ErrorKind">
/// The kind of an error code, or <see langword="null"/> when unknown (a hand-written catalog that leaves it out) or for
/// a message entry.
/// </param>
public sealed record ResourceCatalogEntry(
    string Code,
    ResourceCatalogKind Kind,
    string Package,
    string TypeName,
    string Name,
    string Group,
    IReadOnlyList<ResourceCatalogParam>? Params = null,
    string? Description = null,
    ResourceCatalogErrorKind? ErrorKind = null
)
{
    /// <summary>The declaring class and constant name, formatted as <c>{TypeName}.{Name}</c>.</summary>
    public string QualifiedName => $"{TypeName}.{Name}";
}

/// <summary>
/// Exposes the error and message codes compiled into an assembly by <c>Headless.Resources.Generator</c>,
/// enabling zero-reflection wire-contract discovery.
/// </summary>
public interface IResourceCatalog
{
    /// <summary>Every error and message code entry generated in the assembly.</summary>
    IReadOnlyList<ResourceCatalogEntry> Entries { get; }
}

/// <summary>
/// Registers a generated <see cref="IResourceCatalog"/> implementation at the assembly level so
/// <c>HeadlessWireContract</c> can read generated error and message codes without scanning exported types.
/// </summary>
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
/// Names the parameters that the catalog entry of an error code declares. <c>Headless.Resources.Generator</c> writes it
/// on every generated error code, and with no name when the entry declares none.
/// </summary>
/// <remarks>
/// The build rule HF3008 reads it, also from a compiled reference, which has no catalog file to look at. A code without
/// it has unknown parameters, so the rule says nothing about that code.
/// </remarks>
[AttributeUsage(AttributeTargets.Field, AllowMultiple = false, Inherited = false)]
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class ResourceCatalogParamsAttribute : Attribute
{
    /// <summary>Names the declared parameters of an error code.</summary>
    /// <param name="names">The camelCase keys in <see cref="Error.Params"/>, or none.</param>
    public ResourceCatalogParamsAttribute(params string[] names)
    {
        Argument.IsNotNull(names);
        Names = names;
    }

    /// <summary>The camelCase keys in <see cref="Error.Params"/>, or empty when the entry declares none.</summary>
    public IReadOnlyList<string> Names { get; }
}

/// <summary>
/// Marks a <see langword="partial"/> class for <c>Headless.Resources.Generator</c> to generate an
/// <c>IErrorDescriptionLocalizer</c> implementation backed by the assembly's generated error catalogs.
/// </summary>
/// <remarks>
/// Secondary opt-in mechanism intended for overriding external or framework error codes at the HTTP
/// <c>ProblemDetails</c> edge. Primary application localization should call the generated <c>*Errors</c>,
/// <c>*Messages</c>, and <c>*Text</c> catalogs directly.
/// </remarks>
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
