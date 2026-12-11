// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Headless.Checks;
using Headless.Http;
using Headless.Primitives;

namespace Headless.Api;

/// <summary>
/// Reads the wire contract a client of a Headless API branches on from the constants themselves: every
/// <c>public const string</c> of a public static <c>*ErrorCodes</c> class with its <see cref="ErrorCodeStatusAttribute"/>,
/// and every constant of <see cref="HttpHeaderNames"/>.
/// </summary>
/// <remarks>
/// The OpenAPI document's <c>x-headless-error-codes</c> and <c>x-headless-headers</c> extensions are built from it, so a
/// client reads the codes and header names from the document the server publishes, never from a copy that can drift.
/// An application's own <c>*ErrorCodes</c> classes are read the same way as the framework's.
/// </remarks>
[PublicAPI]
public static class HeadlessWireContract
{
    /// <summary>
    /// Every public, non-nested static class whose name ends in <c>ErrorCodes</c> in <paramref name="assemblies"/>,
    /// ordered by full name. Dynamic assemblies, and assemblies whose types cannot be listed, are skipped.
    /// </summary>
    /// <param name="assemblies">The assemblies to search. A repeated assembly is read once.</param>
    /// <returns>The classes, whether or not their constants carry <see cref="ErrorCodeStatusAttribute"/>.</returns>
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
                )
                .OrderBy(type => type.FullName, StringComparer.Ordinal),
        ];
    }

    /// <summary>
    /// Reads the error codes of <paramref name="errorCodeClasses"/>, nested public classes included, ordered by code.
    /// </summary>
    /// <param name="errorCodeClasses">The <c>*ErrorCodes</c> classes to read.</param>
    /// <returns>
    /// One entry per code, and a problem for each constant without <see cref="ErrorCodeStatusAttribute"/> (left out of the
    /// codes) and for each code two constants declare with different statuses or field-error flags (the entry then
    /// lists every status either declares).
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="errorCodeClasses"/> is <see langword="null"/>.</exception>
    public static WireErrorCodeReading ReadErrorCodes(IEnumerable<Type> errorCodeClasses)
    {
        Argument.IsNotNull(errorCodeClasses);

        var constants = new List<WireErrorCodeConstant>();
        var problems = new List<string>();

        foreach (var type in errorCodeClasses)
        {
            _ReadConstants(type, constants, problems);
        }

        var codes = new List<WireErrorCode>();

        foreach (var group in constants.GroupBy(constant => constant.Code, StringComparer.Ordinal))
        {
            var first = group.First();

            // The same code declared twice (GeneralErrorCodes.Forbidden repeats ApiResultErrorCodes.Forbidden) must
            // describe one wire behavior, or a client could not tell which status the code means.
            foreach (var other in group.Skip(1))
            {
                if (!other.Statuses.SequenceEqual(first.Statuses) || other.IsFieldError != first.IsFieldError)
                {
                    problems.Add(
                        $"{other.QualifiedName} declares {first.Code} with statuses [{string.Join(", ", other.Statuses)}] "
                            + $"(field error: {other.IsFieldError}), but {first.QualifiedName} declares "
                            + $"[{string.Join(", ", first.Statuses)}] (field error: {first.IsFieldError})."
                    );
                }
            }

            codes.Add(
                new WireErrorCode(
                    first.Code,
                    [.. group.SelectMany(constant => constant.Statuses).Distinct().Order()],
                    group.Any(constant => constant.IsFieldError),
                    [.. group.OrderBy(constant => constant.QualifiedName, StringComparer.Ordinal)]
                )
            );
        }

        codes.Sort((left, right) => string.CompareOrdinal(left.Code, right.Code));

        return new WireErrorCodeReading(codes, problems);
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

    private static void _ReadConstants(Type type, List<WireErrorCodeConstant> constants, List<string> problems)
    {
        foreach (var field in _PublicStringConstants(type))
        {
            var code = (string)field.GetRawConstantValue()!;
            var qualifiedName = $"{_DisplayName(type)}.{field.Name}";
            var attribute = field.GetCustomAttribute<ErrorCodeStatusAttribute>();

            if (attribute is null)
            {
                problems.Add(
                    $"{qualifiedName} ({code}) has no [ErrorCodeStatus]: declare the statuses it answers with."
                );

                continue;
            }

            constants.Add(
                new WireErrorCodeConstant(
                    code,
                    [.. attribute.Statuses.Order()],
                    attribute.IsFieldError,
                    type.Assembly.GetName().Name!,
                    _DisplayName(type),
                    field.Name
                )
            );
        }

        foreach (var nested in type.GetNestedTypes(BindingFlags.Public))
        {
            _ReadConstants(nested, constants, problems);
        }
    }

    private static IEnumerable<FieldInfo> _PublicStringConstants(Type type)
    {
        return type.GetFields(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Where(field => field is { IsLiteral: true, IsInitOnly: false } && field.FieldType == typeof(string));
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
}

/// <summary>One error code of the wire contract, with every constant that declares it.</summary>
/// <param name="Code">The code, such as <c>g:precondition_failed</c>.</param>
/// <param name="Statuses">Every status a response carrying the code can have, ascending.</param>
/// <param name="IsFieldError">
/// Whether the code travels inside the <c>errors</c> map of a 422 response, keyed by field, rather than as the response's
/// own <c>error.code</c>.
/// </param>
/// <param name="Constants">The constants that declare the code, ordered by qualified name.</param>
[PublicAPI]
public sealed record WireErrorCode(
    string Code,
    IReadOnlyList<int> Statuses,
    bool IsFieldError,
    IReadOnlyList<WireErrorCodeConstant> Constants
);

/// <summary>One <c>public const string</c> that declares an error code.</summary>
/// <param name="Code">The code it holds.</param>
/// <param name="Statuses">The statuses its <see cref="ErrorCodeStatusAttribute"/> lists, ascending.</param>
/// <param name="IsFieldError">Its <see cref="ErrorCodeStatusAttribute.IsFieldError"/>.</param>
/// <param name="Package">The name of the assembly, and so the NuGet package, that declares it.</param>
/// <param name="TypeName">The full name of the declaring class, nested classes joined with <c>.</c>.</param>
/// <param name="Name">The constant's name.</param>
[PublicAPI]
public sealed record WireErrorCodeConstant(
    string Code,
    IReadOnlyList<int> Statuses,
    bool IsFieldError,
    string Package,
    string TypeName,
    string Name
)
{
    /// <summary>The declaring class and the constant, as <c>{TypeName}.{Name}</c>.</summary>
    public string QualifiedName => $"{TypeName}.{Name}";
}

/// <summary>The error codes read from a set of <c>*ErrorCodes</c> classes, and what is wrong with them.</summary>
/// <param name="Codes">One entry per code, ordered by code.</param>
/// <param name="Problems">A sentence per constant without a status or per code declared two ways; empty when none.</param>
[PublicAPI]
public sealed record WireErrorCodeReading(IReadOnlyList<WireErrorCode> Codes, IReadOnlyList<string> Problems);

/// <summary>One header name of the wire contract.</summary>
/// <param name="Name">The header's wire name, such as <c>If-Match</c>.</param>
/// <param name="Constant">The <see cref="HttpHeaderNames"/> constant that holds it.</param>
/// <param name="Package">The name of the assembly that declares the constant.</param>
[PublicAPI]
public sealed record WireHeader(string Name, string Constant, string Package);
