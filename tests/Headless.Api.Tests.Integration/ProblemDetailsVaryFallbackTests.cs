// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Headless;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Tests;

/// <summary>
/// A client whose <c>Accept</c> header no problem-details writer matches still gets the localized problem body, written
/// by a fallback that skips the <c>CustomizeProblemDetails</c> hook; it must vary by <c>Accept-Language</c> all the same.
/// </summary>
public sealed class ProblemDetailsVaryFallbackTests : TestBase
{
    [Fact]
    public async Task should_send_vary_accept_language_when_status_code_rewriter_writes_for_a_non_json_client()
    {
        // given: an unknown route is rewritten into a 404 problem; text/html leaves no writer that accepts it
        using var request = new HttpRequestMessage(HttpMethod.Get, "/12345678");
        request.Headers.Accept.ParseAdd("text/html");

        // when
        using var response = await _SendAsync(request);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        _AcceptLanguageCount(response).Should().Be(1);
    }

    [Fact]
    public async Task should_send_vary_accept_language_when_results_problem_writes_for_a_non_json_client()
    {
        // given: the endpoint answers Results.Problem(creator.BadRequest()); text/html leaves no writer that accepts it
        using var request = new HttpRequestMessage(HttpMethod.Get, "/minimal/malformed-syntax");
        request.Headers.Accept.ParseAdd("text/html");

        // when
        using var response = await _SendAsync(request);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        _AcceptLanguageCount(response).Should().Be(1);
    }

    [Fact]
    public async Task should_send_vary_accept_language_when_exception_handler_writes_its_fallback_body()
    {
        // given: the app's only problem writer declines the request, so the handler writes the body itself
        using var request = new HttpRequestMessage(HttpMethod.Post, "/minimal/unprocessable");
        request.Content = new StringContent(string.Empty);

        // when
        using var response = await _SendAsync(
            request,
            services =>
            {
                services.RemoveAll<IProblemDetailsWriter>();
                services.AddSingleton<IProblemDetailsWriter, DecliningProblemDetailsWriter>();
            }
        );

        // then
        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        _AcceptLanguageCount(response).Should().Be(1);
    }

    private async Task<HttpResponseMessage> _SendAsync(
        HttpRequestMessage request,
        Action<IServiceCollection>? configureServices = null
    )
    {
        await using var demo = new WebApplicationFactory<Program>();
        await using var factory = demo.WithWebHostBuilder(builder =>
            builder
                .UseEnvironment(EnvironmentNames.Production)
                .ConfigureLogging(logging => logging.ClearProviders().AddProvider(LoggerProvider))
                .ConfigureTestServices(services => configureServices?.Invoke(services))
        );
        using var client = factory.CreateClient();

        var response = await client.SendAsync(request, AbortToken);
        // Buffer the body before the host is disposed, so the caller can still read the response.
        await response.Content.LoadIntoBufferAsync(AbortToken);
        return response;
    }

    private static int _AcceptLanguageCount(HttpResponseMessage response)
    {
        return response.Headers.Vary.Count(token =>
            token.Equals("Accept-Language", StringComparison.OrdinalIgnoreCase)
        );
    }

    /// <summary>An app writer that handles none of these requests, as one scoped to another media type would.</summary>
    private sealed class DecliningProblemDetailsWriter : IProblemDetailsWriter
    {
        public bool CanWrite(ProblemDetailsContext context) => false;

        public ValueTask WriteAsync(ProblemDetailsContext context) => throw new InvalidOperationException("Declined.");
    }
}
