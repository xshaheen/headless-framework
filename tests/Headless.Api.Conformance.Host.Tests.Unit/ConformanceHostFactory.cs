// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Tests;

/// <summary>The conformance host as the lane runs it: Development, with an optional shorter access-token lifetime.</summary>
internal sealed class ConformanceHostFactory(string? accessTokenLifetime) : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");

        if (accessTokenLifetime is not null)
        {
            builder.UseSetting("Conformance:AccessTokenLifetime", accessTokenLifetime);
        }
    }
}
