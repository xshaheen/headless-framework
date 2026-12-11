// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using System.Text;
using System.Text.Json;
using Headless.Api.Identity.Resources;
using Headless.Api.Resources;
using Headless.Captcha;
using Headless.Features.Resources;
using Headless.FluentValidation.Resources;
using Headless.Http;
using Headless.Idempotency;
using Headless.MultiTenancy.Resources;
using Headless.Permissions.Resources;
using Headless.Primitives;
using Headless.Settings.Resources;

namespace Tests;

/// <summary>
/// Builds <c>eng/wire-contract.json</c>, the error codes and header names a client of a Headless API branches on, from
/// the constants themselves: every <c>public const string</c> of a public <c>*ErrorCodes</c> class with its
/// <see cref="ErrorCodeStatusAttribute"/>, and every constant of <see cref="HttpHeaderNames"/>.
/// </summary>
internal static class WireContractManifest
{
    /// <summary>The path of the committed manifest, relative to the repository root.</summary>
    public const string RelativePath = "eng/wire-contract.json";

    /// <summary>Bumped when the manifest's shape changes, so a generator reading it can refuse a shape it does not know.</summary>
    private const int _SchemaVersion = 1;

    /// <summary>
    /// One type from each assembly that owns an <c>*ErrorCodes</c> class; every public <c>*ErrorCodes</c> class in
    /// those assemblies is read, so a new class in a listed package joins the manifest on its own.
    /// </summary>
    public static readonly IReadOnlyList<Type> AssemblyAnchors =
    [
        typeof(ApiResultErrorCodes),
        typeof(HttpHeaderNames),
        typeof(GeneralErrorCodes),
        typeof(FluentValidatorErrorCodes),
        typeof(TenancyErrorCodes),
        typeof(HttpIdempotencyErrorCodes),
        typeof(CaptchaErrorCodes),
        typeof(IdentityErrorCodes),
        typeof(FeatureErrorCodes),
        typeof(PermissionErrorCodes),
        typeof(SettingErrorCodes),
    ];

    /// <summary>
    /// Public <c>*ErrorCodes</c> classes whose values never reach an HTTP client, by full name, with the reason.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> NonWireClasses = new Dictionary<string, string>(
        StringComparer.Ordinal
    )
    {
        ["Headless.SqlErrorCodes"] =
            "database driver codes used to classify a caught exception, never sent to a client",
    };

    /// <summary>Every public <c>*ErrorCodes</c> class the anchors' assemblies hold, wire or not, nested ones excluded.</summary>
    public static IReadOnlyList<Type> FindErrorCodeClasses(IEnumerable<Type> anchors)
    {
        return anchors
            .Select(anchor => anchor.Assembly)
            .Distinct()
            .SelectMany(assembly => assembly.GetExportedTypes())
            .Where(type =>
                type is { IsAbstract: true, IsSealed: true, IsNested: false }
                && type.Name.EndsWith("ErrorCodes", StringComparison.Ordinal)
            )
            .OrderBy(type => type.FullName, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>Reads the error codes of <paramref name="classes"/>, nested classes included.</summary>
    public static ErrorCodeReading ReadErrorCodes(IEnumerable<Type> classes)
    {
        var constants = new List<ErrorCodeConstant>();
        var problems = new List<string>();

        foreach (var type in classes)
        {
            _ReadConstants(type, constants, problems);
        }

        var codes = new List<ErrorCodeEntry>();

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
                new ErrorCodeEntry(
                    first.Code,
                    first.Statuses,
                    first.IsFieldError,
                    group.OrderBy(constant => constant.QualifiedName, StringComparer.Ordinal).ToList()
                )
            );
        }

        codes.Sort((left, right) => string.CompareOrdinal(left.Code, right.Code));

        return new ErrorCodeReading(codes, problems);
    }

    /// <summary>The header constants of <see cref="HttpHeaderNames"/>, ordered by wire name.</summary>
    public static IReadOnlyList<HeaderEntry> ReadHeaders()
    {
        return _PublicStringConstants(typeof(HttpHeaderNames))
            .Select(field => new HeaderEntry(
                (string)field.GetRawConstantValue()!,
                field.Name,
                typeof(HttpHeaderNames).Assembly.GetName().Name!
            ))
            .OrderBy(header => header.Name, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>Renders the manifest as the committed file's text: two-space indent, LF line ends, a final newline.</summary>
    public static string Render(IReadOnlyList<ErrorCodeEntry> codes, IReadOnlyList<HeaderEntry> headers)
    {
        using var stream = new MemoryStream();

        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true, NewLine = "\n" }))
        {
            writer.WriteStartObject();
            writer.WriteString(
                "$comment",
                "Generated from the *ErrorCodes classes and HttpHeaderNames. Do not edit: run make wire-contract."
            );
            writer.WriteNumber("schemaVersion", _SchemaVersion);

            writer.WriteStartArray("errorCodes");

            foreach (var code in codes)
            {
                writer.WriteStartObject();
                writer.WriteString("code", code.Code);
                writer.WriteStartArray("statuses");

                foreach (var status in code.Statuses)
                {
                    writer.WriteNumberValue(status);
                }

                writer.WriteEndArray();
                writer.WriteBoolean("fieldError", code.IsFieldError);
                writer.WriteStartArray("constants");

                foreach (var constant in code.Constants)
                {
                    writer.WriteStartObject();
                    writer.WriteString("package", constant.Package);
                    writer.WriteString("type", constant.TypeName);
                    writer.WriteString("name", constant.Name);
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
                writer.WriteEndObject();
            }

            writer.WriteEndArray();

            writer.WriteStartArray("headers");

            foreach (var header in headers)
            {
                writer.WriteStartObject();
                writer.WriteString("name", header.Name);
                writer.WriteString("package", header.Package);
                writer.WriteString("constant", header.Constant);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray()) + "\n";
    }

    private static void _ReadConstants(Type type, List<ErrorCodeConstant> constants, List<string> problems)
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
                new ErrorCodeConstant(
                    code,
                    attribute.Statuses.Order().ToList(),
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

    private static string _DisplayName(Type type) => type.FullName!.Replace('+', '.');
}

internal sealed record ErrorCodeConstant(
    string Code,
    IReadOnlyList<int> Statuses,
    bool IsFieldError,
    string Package,
    string TypeName,
    string Name
)
{
    public string QualifiedName => $"{TypeName}.{Name}";
}

internal sealed record ErrorCodeEntry(
    string Code,
    IReadOnlyList<int> Statuses,
    bool IsFieldError,
    IReadOnlyList<ErrorCodeConstant> Constants
);

internal sealed record ErrorCodeReading(IReadOnlyList<ErrorCodeEntry> Codes, IReadOnlyList<string> Problems);

internal sealed record HeaderEntry(string Name, string Constant, string Package);
