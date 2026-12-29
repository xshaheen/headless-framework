// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.Extensions.DependencyInjection;

namespace Tests.Helpers;

internal static class TestValidationRegistration
{
    // One call site for the whole project: ASP.NET Core's generator stops on a second one.
    public static void AddTestValidation(this IServiceCollection services) => services.AddValidation();
}
