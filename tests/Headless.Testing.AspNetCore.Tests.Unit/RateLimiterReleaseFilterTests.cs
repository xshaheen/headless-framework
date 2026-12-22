// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Threading.RateLimiting;
using Headless.Testing.AspNetCore;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Http;

namespace Tests;

public sealed class RateLimiterReleaseFilterTests : TestBase
{
    [Fact]
    public void should_find_the_private_limiter_field_of_the_rate_limiting_middleware()
    {
        // A null field means this ASP.NET Core version renamed it or its type, so disposed hosts leak again, unless
        // that version fixed https://github.com/dotnet/aspnetcore/issues/66434 and the filter can go.
        var field = RateLimiterReleaseFilter.EndpointLimiterField;

        field.Should().NotBeNull();
        field!.FieldType.Should().Be<PartitionedRateLimiter<HttpContext>>();
    }
}
