// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;
using Headless.Api.Identity;
using Headless.Captcha;
using Headless.Features;
using Headless.FluentValidation;
using Headless.Http;
using Headless.Idempotency;
using Headless.MultiTenancy;
using Headless.Permissions;
using Headless.Primitives;
using Headless.Settings;

namespace Tests;

/// <summary>
/// The framework's own error codes, from its generated <c>*Errors</c> catalogs and its public <c>*ErrorCodes</c>
/// classes, read with <see cref="HeadlessWireContract"/>, the reader the OpenAPI document's <c>x-headless-error-codes</c>
/// table uses.
/// </summary>
internal static class FrameworkErrorCodes
{
    /// <summary>
    /// One type from each assembly that owns error codes; every generated catalog and public <c>*ErrorCodes</c> class in
    /// those assemblies is read, so a new one in a listed package is checked on its own.
    /// </summary>
    public static readonly IReadOnlyList<Type> AssemblyAnchors =
    [
        typeof(ApiResultErrorCodes),
        typeof(HttpHeaderNames),
        typeof(GeneralErrors),
        typeof(FluentValidatorErrorCodes),
        typeof(TenancyErrors),
        typeof(HttpIdempotencyErrors),
        typeof(CaptchaErrors),
        typeof(IdentityErrors),
        typeof(FeatureErrors),
        typeof(PermissionErrors),
        typeof(SettingErrors),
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
    public static IReadOnlyList<Type> FindClasses()
    {
        return HeadlessWireContract.FindErrorCodeClasses(AssemblyAnchors.Select(anchor => anchor.Assembly));
    }

    /// <summary>The classes whose codes reach a client: <see cref="FindClasses"/> without <see cref="NonWireClasses"/>.</summary>
    public static IEnumerable<Type> WireClasses()
    {
        return FindClasses().Where(type => !NonWireClasses.ContainsKey(type.FullName!));
    }

    /// <summary>
    /// Reads every wire error code of the anchors' assemblies, catalogs included, without the constants of
    /// <see cref="NonWireClasses"/>.
    /// </summary>
    public static IReadOnlyList<WireErrorCode> Read()
    {
        return HeadlessWireContract
            .ReadErrorCodes(AssemblyAnchors.Select(anchor => anchor.Assembly))
            .Select(code =>
                code with
                {
                    Constants = [.. code.Constants.Where(constant => !_IsNonWire(constant.TypeName))],
                }
            )
            .Where(code => code.Constants.Count > 0)
            .ToList();
    }

    // A nested class such as Headless.SqlErrorCodes.PostgreSql belongs to its listed outer class.
    private static bool _IsNonWire(string typeName)
    {
        return NonWireClasses.Keys.Any(name =>
            string.Equals(typeName, name, StringComparison.Ordinal)
            || typeName.StartsWith(name + ".", StringComparison.Ordinal)
            || typeName.StartsWith(name + "+", StringComparison.Ordinal)
        );
    }
}
