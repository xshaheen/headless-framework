// Copyright (c) Mahmoud Shaheen. All rights reserved.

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
/// The framework's own <c>*ErrorCodes</c> classes, read with <see cref="HeadlessWireContract"/>, the reader the OpenAPI
/// document's <c>x-headless-error-codes</c> table uses: every <c>public const string</c> of a public <c>*ErrorCodes</c>
/// class with its <see cref="ErrorCodeStatusAttribute"/>.
/// </summary>
internal static class FrameworkErrorCodes
{
    /// <summary>
    /// One type from each assembly that owns an <c>*ErrorCodes</c> class; every public <c>*ErrorCodes</c> class in
    /// those assemblies is read, so a new class in a listed package is checked on its own.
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
    public static IReadOnlyList<Type> FindClasses()
    {
        return HeadlessWireContract.FindErrorCodeClasses(AssemblyAnchors.Select(anchor => anchor.Assembly));
    }

    /// <summary>The classes whose codes reach a client: <see cref="FindClasses"/> without <see cref="NonWireClasses"/>.</summary>
    public static IEnumerable<Type> WireClasses()
    {
        return FindClasses().Where(type => !NonWireClasses.ContainsKey(type.FullName!));
    }

    /// <summary>Reads the codes of <see cref="WireClasses"/>.</summary>
    public static WireErrorCodeReading Read()
    {
        return HeadlessWireContract.ReadErrorCodes(WireClasses());
    }
}
