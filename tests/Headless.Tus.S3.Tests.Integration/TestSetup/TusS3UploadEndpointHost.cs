// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Net.Http.Headers;
using Amazon.S3;
using Headless.Hosting;
using Headless.Tus;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Tests.TestSetup;

/// <summary>
/// One upload endpoint over the store <c>UseS3</c> registers, as an application declares it, so a test sees what the
/// endpoint's expiry and retention store and cost. A storage failure answers 500.
/// </summary>
internal sealed class TusS3UploadEndpointHost : IAsyncDisposable
{
    private const string _Route = "/uploads";

    private readonly WebApplication _app;
    private readonly HttpClient _client;

    private TusS3UploadEndpointHost(WebApplication app)
    {
        _app = app;
        _client = app.GetTestClient();
    }

    public ITusUploadLifecycleStore Store => _app.Services.GetRequiredService<TusS3Store>();

    public static async Task<TusS3UploadEndpointHost> StartAsync(
        S3TestClient s3,
        TusS3StoreOptions storeOptions,
        ILoggerProvider loggerProvider,
        TimeProvider? timeProvider,
        Action<TusUploadEndpointOptions> configure,
        CancellationToken cancellationToken
    )
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(loggerProvider);
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(s3.S3);
        // The test provisions the bucket, and a check in the background would count among an upload's requests.
        builder.Services.DisableResourceStartupChecks();

        if (timeProvider is not null)
        {
            builder.Services.AddSingleton(timeProvider);
        }

        builder.Services.AddHeadlessTus(tus =>
        {
            tus.UseS3(options =>
            {
                options.Bucket = storeOptions.Bucket;
                options.Prefix = storeOptions.Prefix;
                options.Provider = storeOptions.Provider;
                options.PartSize = storeOptions.PartSize;
            });
            // The test runs each pass itself.
            tus.ConfigureExpiredUploadsCleanup(static options => options.Enabled = false);
            tus.AddUploadEndpoint(options =>
                {
                    options.MaxSize = 1024 * 1024;
                    options.AllowEmptyUploads = true;
                    configure(options);
                })
                .OwnedBy(static _ => "alice");
        });

        var app = builder.Build();
        app.Use(
            static async (HttpContext context, RequestDelegate next) =>
            {
                try
                {
                    await next(context);
                }
                catch (AmazonS3Exception)
                {
                    context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                }
            }
        );
        app.MapHeadlessTus(_Route);
        await app.StartAsync(cancellationToken);

        return new TusS3UploadEndpointHost(app);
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

    public Task<HttpResponseMessage> PatchAsync(
        string location,
        byte[] body,
        long offset,
        CancellationToken cancellationToken
    )
    {
        return _SendAsync(
            HttpMethod.Patch,
            location,
            request =>
            {
                request.Headers.Add("Upload-Offset", offset.ToString(CultureInfo.InvariantCulture));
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
}
