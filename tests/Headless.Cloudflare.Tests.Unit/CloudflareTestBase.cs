// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Text;
using Headless.Cloudflare;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;

namespace Tests;

/// <summary>Builds the Cloudflare services over a fake clock and a stub Cloudflare API.</summary>
public abstract class CloudflareTestBase : TestBase
{
    protected const string ZoneId = "023e105f4ecef8ad9ca31a8372d0c353";
    protected const string ApiToken = "test-api-token";

    protected const string SuccessBody =
        """{"result":{"id":"023e105f4ecef8ad9ca31a8372d0c353"},"success":true,"errors":[],"messages":[]}""";

    private readonly List<ServiceProvider> _providers = [];

    protected TimerSignalingFakeTimeProvider Clock { get; } =
        new(new DateTimeOffset(2026, 12, 9, 10, 0, 0, TimeSpan.Zero));

    /// <summary>Builds a provider whose every named <see cref="HttpClient"/> answers through <paramref name="handler"/>.</summary>
    protected ServiceProvider BuildProvider(
        Action<HeadlessCloudflareSetupBuilder> configure,
        HttpMessageHandler? handler = null,
        Action<IServiceCollection>? configureServices = null
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(Clock);
        services.AddHeadlessCloudflare(configure);

        if (handler is not null)
        {
            services.ConfigureAll<HttpClientFactoryOptions>(options =>
                options.HttpMessageHandlerBuilderActions.Add(builder => builder.PrimaryHandler = handler)
            );
        }

        configureServices?.Invoke(services);

        var provider = services.BuildServiceProvider();
        _providers.Add(provider);

        return provider;
    }

    protected static HttpResponseMessage Json(HttpStatusCode statusCode, string body) =>
        new(statusCode) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    protected static HttpResponseMessage Success() => Json(HttpStatusCode.OK, SuccessBody);

    protected static void DefaultZone(CloudflareCachePurgerOptions options)
    {
        options.ZoneId = ZoneId;
        options.ApiToken = ApiToken;
    }

    protected override ValueTask DisposeAsyncCore()
    {
        foreach (var provider in _providers)
        {
            provider.Dispose();
        }

        return base.DisposeAsyncCore();
    }
}
