// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.CompilerServices;
using Headless.Api.ServiceDefaults;

namespace Tests;

/// <summary>
/// Pins the host's process-wide FluentValidation defaults before any test runs, so validator tests do not depend on
/// whether <see cref="CloudflareComposedHostTests"/> (which calls <c>AddHeadless()</c>) ran before them.
/// </summary>
internal static class ModuleInitializer
{
    [ModuleInitializer]
    internal static void Initialize()
    {
        SetupApi.ConfigureGlobalSettings();
    }
}
