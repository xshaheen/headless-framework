// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.IO.Compression;
using Headless.Api;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Tests.Http;

/// <summary>Pins which encoding <c>AddHeadlessApiResponseCompression</c> picks for what the client accepts.</summary>
public sealed class ApiResponseCompressionTests : TestBase
{
    private static readonly string _Text = string.Join(' ', Enumerable.Repeat("headless", 500));

    [Theory]
    [InlineData("gzip, deflate, br, zstd", "zstd")]
    [InlineData("gzip, deflate, br", "br")]
    [InlineData("gzip", "gzip")]
    [InlineData("br;q=1.0, zstd;q=0.5", "br")]
    public async Task should_compress_with_the_first_encoding_the_client_prefers(string accepted, string expected)
    {
        // given
        await using var app = await _StartAsync();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/text");
        request.Headers.Add("Accept-Encoding", accepted);

        // when
        using var response = await app.GetTestClient().SendAsync(request, AbortToken);

        // then
        response.Content.Headers.ContentEncoding.Should().Equal(expected);
        await using var body = await response.Content.ReadAsStreamAsync(AbortToken);
        await using var decoded = _Decode(body, expected);
        using var reader = new StreamReader(decoded);
        (await reader.ReadToEndAsync(AbortToken)).Should().Be(_Text);
    }

    [Fact]
    public async Task should_not_compress_when_the_client_accepts_no_offered_encoding()
    {
        // given
        await using var app = await _StartAsync();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/text");
        request.Headers.Add("Accept-Encoding", "deflate");

        // when
        using var response = await app.GetTestClient().SendAsync(request, AbortToken);

        // then
        response.Content.Headers.ContentEncoding.Should().BeEmpty();
        (await response.Content.ReadAsStringAsync(AbortToken)).Should().Be(_Text);
    }

    private static Stream _Decode(Stream body, string encoding)
    {
        return encoding switch
        {
            "zstd" => new ZstandardStream(body, CompressionMode.Decompress),
            "br" => new BrotliStream(body, CompressionMode.Decompress),
            _ => new GZipStream(body, CompressionMode.Decompress),
        };
    }

    private async Task<WebApplication> _StartAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddHeadlessApiResponseCompression();

        var app = builder.Build();
        app.UseResponseCompression();
        app.MapGet("/text", () => TypedResults.Text(_Text));
        await app.StartAsync(AbortToken);

        return app;
    }
}
