// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Headless.Checks;
using Headless.Http;
using Headless.Primitives;

namespace Headless.Api;

/// <summary>
/// Reads the wire contract a client of a Headless API branches on: generated resource catalogs registered via
/// <see cref="ResourceCatalogAttribute"/> (zero exported-type reflection), legacy public static <c>*ErrorCodes</c>
/// classes, and every constant of <see cref="HttpHeaderNames"/>.
/// </summary>
/// <remarks>
/// The OpenAPI document's <c>x-headless-error-codes</c>, <c>x-headless-message-codes</c>, and <c>x-headless-headers</c>
/// extensions are built from it, so a client reads the codes and header names from the document the server publishes,
/// never from a copy that can drift. Error codes are decoupled from HTTP status codes; HTTP statuses are owned by
/// <c>Result&lt;T&gt;</c>, the exception handler, and per-endpoint <see cref="ProducesErrorCodeAttribute"/> metadata.
/// </remarks>
public static class HeadlessWireContract
{
    /// <summary>
    /// Reads every <see cref="ResourceCatalogEntry"/> registered via assembly-level
    /// <see cref="ResourceCatalogAttribute"/> on <paramref name="assemblies"/> without scanning exported types.
    /// </summary>
    /// <param name="assemblies">The assemblies to inspect. A repeated assembly is read once.</param>
    /// <returns>All catalog entries registered in those assemblies.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="assemblies"/> is <see langword="null"/>.</exception>
    public static IReadOnlyList<ResourceCatalogEntry> ReadResourceCatalogs(IEnumerable<Assembly> assemblies)
    {
        Argument.IsNotNull(assemblies);

        var entries = new List<ResourceCatalogEntry>();

        foreach (var assembly in assemblies.Distinct())
        {
            if (assembly.IsDynamic)
            {
                continue;
            }

            foreach (var attribute in _CatalogAttributes(assembly))
            {
                entries.AddRange(attribute.CreateCatalog().Entries);
            }
        }

        return entries;
    }

    /// <summary>
    /// Every public, non-nested static class whose name ends in <c>ErrorCodes</c> in <paramref name="assemblies"/>,
    /// excluding non-wire driver code classes such as <see cref="SqlErrorCodes"/>, ordered by full name. Dynamic
    /// assemblies, and assemblies whose types cannot be listed, are skipped.
    /// </summary>
    /// <param name="assemblies">The assemblies to search. A repeated assembly is read once.</param>
    /// <returns>The discovered <c>*ErrorCodes</c> classes.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="assemblies"/> is <see langword="null"/>.</exception>
    public static IReadOnlyList<Type> FindErrorCodeClasses(IEnumerable<Assembly> assemblies)
    {
        Argument.IsNotNull(assemblies);

        return
        [
            .. assemblies
                .Distinct()
                .Where(assembly => !assembly.IsDynamic)
                .SelectMany(_ExportedTypes)
                .Where(type =>
                    type is { IsAbstract: true, IsSealed: true, IsNested: false }
                    && type.Name.EndsWith("ErrorCodes", StringComparison.Ordinal)
                    && type != typeof(SqlErrorCodes)
                )
                .OrderBy(type => type.FullName, StringComparer.Ordinal),
        ];
    }

    /// <summary>
    /// Reads all error codes declared in <paramref name="assemblies"/> from both zero-reflection
    /// <see cref="ResourceCatalogAttribute"/> registrations and public <c>*ErrorCodes</c> classes, ordered by code.
    /// </summary>
    /// <param name="assemblies">The assemblies to inspect. A repeated assembly is read once.</param>
    /// <returns>One <see cref="WireErrorCode"/> per distinct code, ordered ordinally.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="assemblies"/> is <see langword="null"/>.</exception>
    public static IReadOnlyList<WireErrorCode> ReadErrorCodes(IEnumerable<Assembly> assemblies)
    {
        Argument.IsNotNull(assemblies);

        var assemblyList = assemblies.Distinct().ToList();

        return ReadErrorCodes(assemblyList, assemblyList);
    }

    /// <summary>
    /// Reads generated resource catalogs from <paramref name="catalogAssemblies"/> and public <c>*ErrorCodes</c>
    /// classes from <paramref name="errorCodeClassAssemblies"/>, ordered by code.
    /// </summary>
    internal static IReadOnlyList<WireErrorCode> ReadErrorCodes(
        IEnumerable<Assembly> catalogAssemblies,
        IEnumerable<Assembly> errorCodeClassAssemblies
    )
    {
        Argument.IsNotNull(catalogAssemblies);
        Argument.IsNotNull(errorCodeClassAssemblies);

        return ReadErrorCodes(ReadResourceCatalogs(catalogAssemblies), FindErrorCodeClasses(errorCodeClassAssemblies));
    }

    internal static IReadOnlyList<WireErrorCode> ReadErrorCodes(
        IEnumerable<ResourceCatalogEntry> catalogEntries,
        IEnumerable<Type> errorCodeClasses
    )
    {
        Argument.IsNotNull(catalogEntries);
        Argument.IsNotNull(errorCodeClasses);

        var constants = new List<WireCodeConstant>();
        var paramsByCode = new Dictionary<string, IReadOnlyList<ResourceCatalogParam>?>(StringComparer.Ordinal);
        var descriptionByCode = new Dictionary<string, string?>(StringComparer.Ordinal);

        foreach (
            var entry in catalogEntries
                .Where(entry => entry.Kind == ResourceCatalogKind.Error)
                .OrderBy(entry => entry.QualifiedName, StringComparer.Ordinal)
                .ThenBy(entry => entry.Package, StringComparer.Ordinal)
        )
        {
            constants.Add(new WireCodeConstant(entry.Code, entry.Package, entry.TypeName, entry.Name, entry.Group));

            if (entry.Params is not null)
            {
                if (!paramsByCode.TryGetValue(entry.Code, out var existing))
                {
                    paramsByCode[entry.Code] = entry.Params;
                }
                else if (existing is not null && !existing.SequenceEqual(entry.Params))
                {
                    // Two catalogs disagree on the parameter contract for the same code; treat it as unknown.
                    paramsByCode[entry.Code] = null;
                }
            }

            _MergeDescription(descriptionByCode, entry.Code, entry.Description);
        }

        foreach (var type in errorCodeClasses)
        {
            _ReadConstants(type, constants);
        }

        return _GroupErrorCodes(constants, paramsByCode, descriptionByCode);
    }

    /// <summary>
    /// Reads the error codes of <paramref name="errorCodeClasses"/>, nested public classes included, ordered by code.
    /// </summary>
    /// <param name="errorCodeClasses">The <c>*ErrorCodes</c> classes to read.</param>
    /// <returns>One entry per distinct code, ordered ordinally.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="errorCodeClasses"/> is <see langword="null"/>.</exception>
    public static IReadOnlyList<WireErrorCode> ReadErrorCodes(IEnumerable<Type> errorCodeClasses)
    {
        Argument.IsNotNull(errorCodeClasses);

        var constants = new List<WireCodeConstant>();

        foreach (var type in errorCodeClasses)
        {
            _ReadConstants(type, constants);
        }

        return _GroupErrorCodes(constants);
    }

    /// <summary>
    /// Reads all message codes registered in <paramref name="assemblies"/> via
    /// <see cref="ResourceCatalogAttribute"/> without scanning exported types, ordered by code.
    /// </summary>
    /// <param name="assemblies">The assemblies to inspect. A repeated assembly is read once.</param>
    /// <returns>One <see cref="WireMessageCode"/> per distinct message code, ordered ordinally.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="assemblies"/> is <see langword="null"/>.</exception>
    public static IReadOnlyList<WireMessageCode> ReadMessageCodes(IEnumerable<Assembly> assemblies)
    {
        Argument.IsNotNull(assemblies);

        return ReadMessageCodes(ReadResourceCatalogs(assemblies));
    }

    internal static IReadOnlyList<WireMessageCode> ReadMessageCodes(IEnumerable<ResourceCatalogEntry> catalogEntries)
    {
        Argument.IsNotNull(catalogEntries);

        var constants = new List<WireCodeConstant>();
        var descriptionByCode = new Dictionary<string, string?>(StringComparer.Ordinal);

        foreach (
            var entry in catalogEntries
                .Where(entry => entry.Kind == ResourceCatalogKind.Message)
                .OrderBy(entry => entry.QualifiedName, StringComparer.Ordinal)
                .ThenBy(entry => entry.Package, StringComparer.Ordinal)
        )
        {
            constants.Add(new WireCodeConstant(entry.Code, entry.Package, entry.TypeName, entry.Name, entry.Group));
            _MergeDescription(descriptionByCode, entry.Code, entry.Description);
        }

        return
        [
            .. constants
                .Distinct()
                .GroupBy(constant => constant.Code, StringComparer.Ordinal)
                .Select(group => new WireMessageCode(
                    group.Key,
                    [.. group.OrderBy(constant => constant.QualifiedName, StringComparer.Ordinal)],
                    descriptionByCode.TryGetValue(group.Key, out var description) ? description : null
                ))
                .OrderBy(entry => entry.Code, StringComparer.Ordinal),
        ];
    }

    /// <summary>The header names of <see cref="HttpHeaderNames"/>, ordered by wire name.</summary>
    /// <returns>One entry per constant.</returns>
    public static IReadOnlyList<WireHeader> ReadHeaders()
    {
        var package = typeof(HttpHeaderNames).Assembly.GetName().Name!;

        return
        [
            .. _PublicStringConstants(typeof(HttpHeaderNames))
                .Select(field => new WireHeader((string)field.GetRawConstantValue()!, field.Name, package))
                .OrderBy(header => header.Name, StringComparer.Ordinal),
        ];
    }

    private static void _MergeDescription(
        Dictionary<string, string?> descriptionByCode,
        string code,
        string? description
    )
    {
        if (string.IsNullOrWhiteSpace(description))
        {
            return;
        }

        if (!descriptionByCode.TryGetValue(code, out var existing))
        {
            descriptionByCode[code] = description;
        }
        else if (existing is not null && !string.Equals(existing, description, StringComparison.Ordinal))
        {
            // Two catalogs disagree on the description for the same code; omit rather than picking one arbitrarily.
            descriptionByCode[code] = null;
        }
    }

    private static List<WireErrorCode> _GroupErrorCodes(
        List<WireCodeConstant> constants,
        Dictionary<string, IReadOnlyList<ResourceCatalogParam>?>? paramsByCode = null,
        Dictionary<string, string?>? descriptionByCode = null
    )
    {
        return
        [
            .. constants
                .Distinct()
                .GroupBy(constant => constant.Code, StringComparer.Ordinal)
                .Select(group => new WireErrorCode(
                    group.Key,
                    [.. group.OrderBy(constant => constant.QualifiedName, StringComparer.Ordinal)],
                    paramsByCode is not null && paramsByCode.TryGetValue(group.Key, out var parameters)
                        ? parameters
                        : null,
                    descriptionByCode is not null && descriptionByCode.TryGetValue(group.Key, out var description)
                        ? description
                        : null
                ))
                .OrderBy(entry => entry.Code, StringComparer.Ordinal),
        ];
    }

    private static void _ReadConstants(Type type, List<WireCodeConstant> constants)
    {
        foreach (var field in _PublicStringConstants(type))
        {
            var code = (string)field.GetRawConstantValue()!;

            constants.Add(
                new WireCodeConstant(
                    code,
                    type.Assembly.GetName().Name!,
                    _DisplayName(type),
                    field.Name,
                    _GroupName(type)
                )
            );
        }

        foreach (var nested in type.GetNestedTypes(BindingFlags.Public))
        {
            _ReadConstants(nested, constants);
        }
    }

    private static IEnumerable<FieldInfo> _PublicStringConstants(Type type)
    {
        return type.GetFields(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Where(field => field is { IsLiteral: true, IsInitOnly: false } && field.FieldType == typeof(string));
    }

    private static IEnumerable<ResourceCatalogAttribute> _CatalogAttributes(Assembly assembly)
    {
        try
        {
            return assembly.GetCustomAttributes<ResourceCatalogAttribute>();
        }
        catch (Exception exception)
            when (exception is FileNotFoundException or FileLoadException or BadImageFormatException)
        {
            return [];
        }
    }

    private static Type[] _ExportedTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetExportedTypes();
        }
        catch (ReflectionTypeLoadException exception)
        {
            // A type whose dependency is missing cannot load; the rest of the assembly still can.
            return [.. exception.Types.OfType<Type>().Where(type => type.IsPublic)];
        }
        catch (Exception exception)
            when (exception is FileNotFoundException or FileLoadException or BadImageFormatException)
        {
            // An assembly whose own references cannot load holds no class this reader could load anyway.
            return [];
        }
    }

    private static string _DisplayName(Type type) => type.FullName!.Replace('+', '.');

    // The class a client names the constants after: the declaring class and its nesting, without the namespace.
    private static string _GroupName(Type type)
    {
        var name = _DisplayName(type);

        return string.IsNullOrEmpty(type.Namespace) ? name : name[(type.Namespace.Length + 1)..];
    }
}

/// <summary>One error code of the wire contract, with every constant that declares it.</summary>
/// <param name="Code">The code, such as <c>g:precondition_failed</c>.</param>
/// <param name="Constants">The constants that declare the code, ordered by qualified name.</param>
/// <param name="Params">
/// The error parameters declared by a generated resource catalog: empty when the catalog declares none, or
/// <see langword="null"/> when unknown (such as a hand-written <c>*ErrorCodes</c> class or an endpoint-only
/// <see cref="ProducesErrorCodeAttribute"/>).
/// </param>
/// <param name="Description">Optional description declared in the neutral resource catalog.</param>
public sealed record WireErrorCode(
    string Code,
    IReadOnlyList<WireCodeConstant> Constants,
    IReadOnlyList<ResourceCatalogParam>? Params = null,
    string? Description = null
);

/// <summary>One message code of the wire contract, with every constant that declares it.</summary>
/// <param name="Code">The code, such as <c>order:cancelled</c>.</param>
/// <param name="Constants">The constants that declare the code, ordered by qualified name.</param>
/// <param name="Description">Optional description declared in the neutral resource catalog.</param>
public sealed record WireMessageCode(
    string Code,
    IReadOnlyList<WireCodeConstant> Constants,
    string? Description = null
);

/// <summary>One <c>public const string</c> that declares an error or message code.</summary>
/// <param name="Code">The code it holds.</param>
/// <param name="Package">The name of the assembly, and so the NuGet package, that declares it.</param>
/// <param name="TypeName">The full name of the declaring class, nested classes joined with <c>.</c>.</param>
/// <param name="Name">The constant's name.</param>
/// <param name="Group">
/// The group a client names the constant under: a generated catalog's class and nested groups without the namespace or
/// the <c>Codes</c> class (<c>OrderErrors.Payment</c>), or an <c>*ErrorCodes</c> class and its nesting without the
/// namespace (<c>CommonErrorCodes</c>).
/// </param>
public sealed record WireCodeConstant(string Code, string Package, string TypeName, string Name, string Group)
{
    /// <summary>The declaring class and the constant, as <c>{TypeName}.{Name}</c>.</summary>
    public string QualifiedName => $"{TypeName}.{Name}";
}

/// <summary>One header name of the wire contract.</summary>
/// <param name="Name">The header's wire name, such as <c>If-Match</c>.</param>
/// <param name="Constant">The <see cref="HttpHeaderNames"/> constant that holds it.</param>
/// <param name="Package">The name of the assembly that declares the constant.</param>
public sealed record WireHeader(string Name, string Constant, string Package);
