// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Net.Http.Headers;
using Azure;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Storage.Blobs;
using Headless.Hosting;
using Headless.Tus;
using Headless.Tus.Internal;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Tests.TestSetup;

/// <summary>
/// One upload endpoint over the store <c>UseAzure</c> registers, as an application declares it, so a test sees what
/// the endpoint's expiry and retention store and cost. A storage failure answers 500.
/// </summary>
internal sealed class TusAzureUploadEndpointHost : IAsyncDisposable
{
    private const string _Route = "/uploads";
    private const string _ArrivedTrailer = "Test-Arrived-Trailer";

    private readonly WebApplication _app;
    private readonly HttpClient _client;

    private TusAzureUploadEndpointHost(WebApplication app)
    {
        _app = app;
        _client = app.GetTestClient();
    }

    /// <param name="fixture">The storage the store writes to.</param>
    /// <param name="storeOptions">Where the store keeps its blobs. The container is provisioned here.</param>
    /// <param name="loggerProvider">Receives the host's log.</param>
    /// <param name="timeProvider">The host's clock.</param>
    /// <param name="requests">Sees every request the store sends, outside the SDK's retries.</param>
    /// <param name="retention">The endpoint's finished-upload retention.</param>
    /// <param name="cancellationToken">Cancels the start.</param>
    public static async Task<TusAzureUploadEndpointHost> StartAsync(
        TusAzureFixture fixture,
        TusAzureStoreOptions storeOptions,
        ILoggerProvider loggerProvider,
        TimeProvider timeProvider,
        HttpPipelinePolicy requests,
        TimeSpan? retention,
        CancellationToken cancellationToken
    )
    {
        await new TusAzureContainerProvisioner(fixture.CreateBlobServiceClient(), storeOptions).ProvisionAsync(
            cancellationToken
        );

        var clientOptions = new BlobClientOptions(BlobClientOptions.ServiceVersion.V2024_11_04);
        clientOptions.AddPolicy(requests, HttpPipelinePosition.PerCall);

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(loggerProvider);
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(new BlobServiceClient(fixture.Container.GetConnectionString(), clientOptions));
        builder.Services.AddSingleton(timeProvider);
        // The container exists, and a check in the background would count among an upload's requests.
        builder.Services.DisableResourceStartupChecks();
        builder.Services.AddHeadlessTus(tus =>
        {
            tus.UseAzure(options =>
            {
                options.ContainerName = storeOptions.ContainerName;
                options.BlobPrefix = storeOptions.BlobPrefix;
            });
            // The test runs each pass itself.
            tus.ConfigureExpiredUploadsCleanup(static options => options.Enabled = false);
            tus.AddUploadEndpoint(options =>
                {
                    options.MaxSize = 1024 * 1024;
                    options.AllowEmptyUploads = true;
                    options.FinishedUploadRetention = retention;
                })
                .OwnedBy(static _ => "alice");
        });

        var app = builder.Build();
        app.Use(_DeliverTrailerAndAnswerStorageFailuresAsync);
        app.MapHeadlessTus(_Route);
        await app.StartAsync(cancellationToken);

        return new TusAzureUploadEndpointHost(app);
    }

    /// <summary>Sends the creating request; a <see langword="null" /> length is declared later.</summary>
    public Task<HttpResponseMessage> CreateAsync(long? uploadLength, CancellationToken cancellationToken)
    {
        return _SendAsync(
            HttpMethod.Post,
            _Route,
            request =>
            {
                if (uploadLength is { } length)
                {
                    request.Headers.Add("Upload-Length", length.ToString(CultureInfo.InvariantCulture));
                }
                else
                {
                    request.Headers.Add("Upload-Defer-Length", "1");
                }
            },
            cancellationToken
        );
    }

    /// <summary>Creates an upload that must succeed and returns its location.</summary>
    public async Task<string> CreateUploadAsync(long? uploadLength, CancellationToken cancellationToken)
    {
        using var response = await CreateAsync(uploadLength, cancellationToken);
        response.StatusCode.Should().Be(HttpStatusCode.Created);

        return response.Headers.Location!.ToString();
    }

    /// <param name="location">The upload.</param>
    /// <param name="body">The bytes to append.</param>
    /// <param name="offset">Where they start.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <param name="checksum">An <c>Upload-Checksum</c> header.</param>
    /// <param name="checksumTrailer">An <c>Upload-Checksum</c> that arrives after the body.</param>
    /// <param name="uploadLength">The upload's length, when this request declares it.</param>
    public Task<HttpResponseMessage> PatchAsync(
        string location,
        byte[] body,
        long offset,
        CancellationToken cancellationToken,
        string? checksum = null,
        string? checksumTrailer = null,
        long? uploadLength = null
    )
    {
        return _SendAsync(
            HttpMethod.Patch,
            location,
            request =>
            {
                request.Headers.Add("Upload-Offset", offset.ToString(CultureInfo.InvariantCulture));

                if (uploadLength is { } length)
                {
                    request.Headers.Add("Upload-Length", length.ToString(CultureInfo.InvariantCulture));
                }

                if (checksum is not null)
                {
                    request.Headers.Add("Upload-Checksum", checksum);
                }

                if (checksumTrailer is not null)
                {
                    request.Headers.Trailer.Add("Upload-Checksum");
                    request.Headers.Add(_ArrivedTrailer, checksumTrailer);
                }

                request.Content = new ByteArrayContent(body);
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/offset+octet-stream");
            },
            cancellationToken
        );
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
    }

    private async Task<HttpResponseMessage> _SendAsync(
        HttpMethod method,
        string uri,
        Action<HttpRequestMessage> configure,
        CancellationToken cancellationToken
    )
    {
        using var request = new HttpRequestMessage(method, uri);
        request.Headers.Add("Tus-Resumable", "1.0.0");
        configure(request);

        return await _client.SendAsync(request, cancellationToken);
    }

    // The test server carries no request trailers, so the test sends the value as a header and the host hands it on the
    // way a server does once it has read the body.
    private static async Task _DeliverTrailerAndAnswerStorageFailuresAsync(HttpContext context, RequestDelegate next)
    {
        if (context.Request.Headers.TryGetValue(_ArrivedTrailer, out var checksum))
        {
            context.Features.Set<IHttpRequestTrailersFeature>(
                new ArrivedTrailers(new HeaderDictionary { ["Upload-Checksum"] = checksum })
            );
        }

        try
        {
            await next(context);
        }
        catch (RequestFailedException)
        {
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
        }
    }

    private sealed class ArrivedTrailers(IHeaderDictionary trailers) : IHttpRequestTrailersFeature
    {
        public bool Available => true;

        public IHeaderDictionary Trailers => trailers;
    }
}
