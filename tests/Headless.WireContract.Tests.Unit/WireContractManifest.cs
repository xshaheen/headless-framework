// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text;
using System.Text.Json;
using Headless.Api;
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
/// Builds <c>eng/wire-contract.json</c>, the error codes and header names a client of a Headless API branches on, with
/// the reader the OpenAPI document's <c>x-headless-error-codes</c> table also uses (<see cref="HeadlessWireContract"/>):
/// every <c>public const string</c> of a public <c>*ErrorCodes</c> class with its <see cref="ErrorCodeStatusAttribute"/>,
/// and every constant of <see cref="HttpHeaderNames"/>.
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
        return HeadlessWireContract.FindErrorCodeClasses(anchors.Select(anchor => anchor.Assembly));
    }

    /// <summary>Reads the error codes of <paramref name="classes"/>, nested classes included.</summary>
    public static WireErrorCodeReading ReadErrorCodes(IEnumerable<Type> classes)
    {
        return HeadlessWireContract.ReadErrorCodes(classes);
    }

    /// <summary>The header constants of <see cref="HttpHeaderNames"/>, ordered by wire name.</summary>
    public static IReadOnlyList<WireHeader> ReadHeaders()
    {
        return HeadlessWireContract.ReadHeaders();
    }

    /// <summary>Renders the manifest as the committed file's text: two-space indent, LF line ends, a final newline.</summary>
    public static string Render(IReadOnlyList<WireErrorCode> codes, IReadOnlyList<WireHeader> headers)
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
}
