// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Headless;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Logging;

namespace Tests;

/// <summary>
/// A problem body is localized to the request culture, so every problem response the framework writes must tell
/// caches it varies by <c>Accept-Language</c>; otherwise a shared cache replays one language's body to every caller.
/// </summary>
public sealed class ProblemDetailsVaryTests : TestBase
{
    [Theory]
    [InlineData("/minimal/unprocessable", HttpStatusCode.UnprocessableEntity)]
    [InlineData("/mvc/unprocessable-entity", HttpStatusCode.UnprocessableEntity)]
    [InlineData("/12345678", HttpStatusCode.NotFound)]
    public async Task should_send_vary_accept_language_once_on_problem_responses(string path, HttpStatusCode status)
    {
        // given
        await using var demo = new WebApplicationFactory<Program>();
        await using var factory = demo.WithWebHostBuilder(builder =>
            builder
                .UseEnvironment(EnvironmentNames.Production)
                .ConfigureLogging(logging => logging.ClearProviders().AddProvider(LoggerProvider))
        );
        using var client = factory.CreateClient();
        using var content = new StringContent(string.Empty);

        // when
        using var response = await client.PostAsync(path, content, AbortToken);

        // then
        response.StatusCode.Should().Be(status);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        response
            .Headers.Vary.Should()
            .ContainSingle(token => token.Equals("Accept-Language", StringComparison.OrdinalIgnoreCase));
    }
}
