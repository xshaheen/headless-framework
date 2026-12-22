// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using Headless.Logging;
using Headless.Testing;
using Headless.Testing.Tests;
using Headless.Tus;
using Headless.Tus.Internal;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.HttpLogging;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using tusdotnet.Interfaces;
using tusdotnet.Stores;

namespace Tests.Endpoint;

public sealed class MapHeadlessTusTests : TestBase
{
    private static TusDiskStore _DiskStore()
    {
        // Constructing the disk store touches no file: it only keeps the path.
        return new TusDiskStore(Path.GetTempPath());
    }

    private static TusEndpointTestHostSetup _WithMaxSize(long maxSize)
    {
        return new TusEndpointTestHostSetup
        {
            ConfigureTus = (tus, store) => tus.UseStore(store).AddUploadEndpoint(options => options.MaxSize = maxSize),
        };
    }

    [Fact]
    public async Task should_complete_an_upload_within_the_limit_through_post_and_patch()
    {
        // given
        await using var host = await TusEndpointTestHost.StartAsync(setup: null, AbortToken);
        var content = "hello world"u8.ToArray();

        // when
        using var created = await host.CreateAsync(content.Length);
        var location = created.Headers.Location!.ToString();
        using var patched = await host.PatchAsync(location, content, offset: 0);

        // then
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        location.Should().StartWith($"{TusEndpointTestHost.Route}/");
        patched.StatusCode.Should().Be(HttpStatusCode.NoContent);
        patched.Headers.GetValues("Upload-Offset").Should().ContainSingle().Which.Should().Be("11");

        using var head = await host.HeadAsync(location);
        head.StatusCode.Should().Be(HttpStatusCode.OK);
        head.Headers.GetValues("Upload-Length").Should().ContainSingle().Which.Should().Be("11");
        head.Headers.GetValues("Upload-Offset").Should().ContainSingle().Which.Should().Be("11");

        var file = await host.Store.GetFileAsync(TusEndpointTestHost.FileIdOf(location), AbortToken);
        await using var stored = await file.GetContentAsync(AbortToken);
        await using var buffer = new MemoryStream();
        await stored.CopyToAsync(buffer, AbortToken);
        buffer.ToArray().Should().Equal(content);
    }

    [Fact]
    public async Task should_answer_413_when_the_declared_length_exceeds_the_maximum_size()
    {
        // given
        await using var host = await TusEndpointTestHost.StartAsync(_WithMaxSize(100), AbortToken);

        // when
        using var atLimit = await host.CreateAsync(uploadLength: 100);
        using var aboveLimit = await host.CreateAsync(uploadLength: 101);

        // then
        atLimit.StatusCode.Should().Be(HttpStatusCode.Created);
        aboveLimit.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
    }

    [Fact]
    public async Task should_answer_413_during_the_write_when_a_deferred_length_upload_exceeds_the_maximum_size()
    {
        // given - the length is not declared, so only the bytes that arrive can break the limit
        await using var host = await TusEndpointTestHost.StartAsync(_WithMaxSize(100), AbortToken);
        var location = await host.CreateUploadAsync(uploadLength: null);

        // when
        using var patched = await host.PatchAsync(location, new byte[101], offset: 0);

        // then
        patched.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
    }

    [Fact]
    public async Task should_answer_413_to_a_write_when_the_maximum_size_was_lowered_below_the_uploads_length()
    {
        // given - an upload created under a 1,000 byte limit, which then drops to 500
        var maxSize = 1000L;
        var setup = new TusEndpointTestHostSetup
        {
            ConfigureTus = static (tus, store) => tus.UseStore(store).AddUploadEndpoint(static _ => { }),
            ConfigureServices = services =>
                services.PostConfigure<TusUploadEndpointOptions>(options => options.MaxSize = maxSize),
        };
        await using var host = await TusEndpointTestHost.StartAsync(setup, AbortToken);
        var location = await host.CreateUploadAsync(uploadLength: 1000);
        using var first = await host.PatchAsync(location, new byte[100], offset: 0);
        maxSize = 500;
        host.Services.GetRequiredService<IOptionsMonitorCache<TusUploadEndpointOptions>>().Clear();

        // when - a write small enough on its own
        using var second = await host.PatchAsync(location, new byte[100], offset: 100);

        // then
        first.StatusCode.Should().Be(HttpStatusCode.NoContent);
        second.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        using var head = await host.HeadAsync(location);
        head.Headers.GetValues("Upload-Offset").Should().ContainSingle().Which.Should().Be("100");
    }

    [Fact]
    public async Task should_accept_a_single_patch_larger_than_the_servers_default_body_limit()
    {
        // given - Kestrel refuses a body above 30,000,000 bytes unless the limit is raised for the request
        const int length = 31 * 1024 * 1024;
        var setup = new TusEndpointTestHostSetup
        {
            ConfigureTus = static (tus, store) =>
                tus.UseStore(store).AddUploadEndpoint(static options => options.MaxSize = 64L * 1024 * 1024),
            UseKestrel = true,
        };
        await using var host = await TusEndpointTestHost.StartAsync(setup, AbortToken);
        var location = await host.CreateUploadAsync(length);

        // when
        using var patched = await host.PatchAsync(location, new byte[length], offset: 0);

        // then
        patched.StatusCode.Should().Be(HttpStatusCode.NoContent);
        patched
            .Headers.GetValues("Upload-Offset")
            .Should()
            .ContainSingle()
            .Which.Should()
            .Be(length.ToString(CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task should_serve_the_upload_when_the_servers_body_limit_cannot_be_changed()
    {
        // given - a server whose body limit is already locked for the request
        var setup = new TusEndpointTestHostSetup
        {
            ConfigureMiddleware = static app =>
                app.Use(
                    static (context, next) =>
                    {
                        context.Features.Set<IHttpMaxRequestBodySizeFeature>(new LockedBodySizeFeature());

                        return next(context);
                    }
                ),
        };
        await using var host = await TusEndpointTestHost.StartAsync(setup, AbortToken);
        var content = "hello world"u8.ToArray();

        // when
        var location = await host.CreateUploadAsync(content.Length);
        using var patched = await host.PatchAsync(location, content, offset: 0);

        // then
        patched.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task should_advertise_the_stores_extensions_without_concatenation()
    {
        // given
        await using var host = await TusEndpointTestHost.StartAsync(setup: null, AbortToken);

        // when
        using var request = new HttpRequestMessage(HttpMethod.Options, TusEndpointTestHost.Route);
        using var response = await host.Client.SendAsync(request, AbortToken);

        // then - the disk store supports concatenation, so only the endpoint can have removed it
        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        var extensions = response.Headers.GetValues("Tus-Extension").Should().ContainSingle().Which.Split(',');
        extensions.Should().NotContain("concatenation");
        extensions
            .Should()
            .Contain(["creation", "creation-with-upload", "creation-defer-length", "termination", "expiration"]);
        response.Headers.GetValues("Tus-Max-Size").Should().ContainSingle().Which.Should().Be("1048576");
    }

    [Theory]
    [InlineData("partial")]
    [InlineData("final;/files/a /files/b")]
    public async Task should_not_accept_a_concatenation_request(string uploadConcat)
    {
        // given
        await using var host = await TusEndpointTestHost.StartAsync(setup: null, AbortToken);

        // when
        using var response = await host.CreateAsync(uploadLength: 10, configure: request =>
            request.Headers.Add("Upload-Concat", uploadConcat)
        );

        // then
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        Directory.EnumerateFileSystemEntries(host.Directory).Should().BeEmpty();
    }

    [Fact]
    public async Task should_keep_an_incomplete_upload_for_24_hours_after_its_last_write_by_default()
    {
        // given
        await using var host = await TusEndpointTestHost.StartAsync(setup: null, AbortToken);

        // when
        using var created = await host.CreateAsync(uploadLength: 100);
        var location = created.Headers.Location!.ToString();

        // then
        // wall-clock: tusdotnet computes Upload-Expires from the system clock and takes no TimeProvider.
        _ExpiresAt(created).Should().BeCloseTo(DateTimeOffset.UtcNow.AddHours(24), TimeSpan.FromMinutes(1));

        // given - the stored deadline is moved near, so only a write that restarts the window can move it back
        await host.Store.SetExpirationAsync(
            TusEndpointTestHost.FileIdOf(location),
            DateTimeOffset.UtcNow.AddHours(1), // wall-clock: as above
            AbortToken
        );

        // when
        using var patched = await host.PatchAsync(location, new byte[10], offset: 0);

        // then
        patched.StatusCode.Should().Be(HttpStatusCode.NoContent);
        // wall-clock: as above
        _ExpiresAt(patched).Should().BeCloseTo(DateTimeOffset.UtcNow.AddHours(24), TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task should_serve_each_named_endpoint_with_its_own_limit()
    {
        // given
        var setup = new TusEndpointTestHostSetup
        {
            ConfigureTus = static (tus, store) =>
            {
                tus.UseStore(store);
                tus.AddUploadEndpoint("avatars", static options => options.MaxSize = 10);
                tus.AddUploadEndpoint("videos", static options => options.MaxSize = 1000);
            },
            Map = static endpoints =>
            {
                endpoints.MapHeadlessTus("/avatars", "avatars");
                endpoints.MapHeadlessTus("/videos", "videos");
            },
        };
        await using var host = await TusEndpointTestHost.StartAsync(setup, AbortToken);

        // when
        using var avatar = await host.CreateAsync(uploadLength: 500, route: "/avatars");
        using var video = await host.CreateAsync(uploadLength: 500, route: "/videos");

        // then
        avatar.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        video.StatusCode.Should().Be(HttpStatusCode.Created);
        video.Headers.Location!.ToString().Should().StartWith("/videos/");
    }

    [Fact]
    public async Task should_use_the_file_lock_provider_registered_in_the_container()
    {
        // given - a provider whose lock is always held by someone else
        var setup = new TusEndpointTestHostSetup
        {
            ConfigureServices = static services => services.AddSingleton<ITusFileLockProvider, HeldLockProvider>(),
        };
        await using var host = await TusEndpointTestHost.StartAsync(setup, AbortToken);
        var location = await host.CreateUploadAsync(uploadLength: 10);

        // when
        using var patched = await host.PatchAsync(location, new byte[10], offset: 0);

        // then
        patched.StatusCode.Should().Be(HttpStatusCode.Locked);
    }

    [Fact]
    public async Task should_throw_at_mapping_time_when_add_headless_tus_was_not_called()
    {
        // given
        await using var app = WebApplication.CreateSlimBuilder().Build();

        // when
        var mapDefault = () => app.MapHeadlessTus("/files");
        var mapNamed = () => app.MapHeadlessTus("/files", "videos");

        // then
        const string message =
            "Headless TUS is not registered. Call services.AddHeadlessTus(tus => …) before mapping an upload endpoint.";
        mapDefault.Should().Throw<InvalidOperationException>().WithMessage(message);
        mapNamed.Should().Throw<InvalidOperationException>().WithMessage(message);
    }

    [Fact]
    public async Task should_throw_at_mapping_time_when_the_named_endpoint_was_not_declared()
    {
        // given - only the default endpoint is declared
        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddHeadlessTus(tus =>
            tus.UseStore(_DiskStore()).AddUploadEndpoint(options => options.MaxSize = 100)
        );
        await using var app = builder.Build();

        // when
        var act = () => app.MapHeadlessTus("/files", "videos");

        // then
        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "The upload endpoint \"videos\" is not declared. Call tus.AddUploadEndpoint(\"videos\", …) inside "
                    + "AddHeadlessTus."
            );
    }

    [Fact]
    public async Task should_throw_at_mapping_time_when_the_default_endpoint_was_not_declared()
    {
        // given - only a named endpoint is declared
        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddHeadlessTus(tus =>
            tus.UseStore(_DiskStore()).AddUploadEndpoint("videos", options => options.MaxSize = 100)
        );
        await using var app = builder.Build();

        // when
        var act = () => app.MapHeadlessTus("/files");

        // then
        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "The default upload endpoint is not declared. Call tus.AddUploadEndpoint(options => …) inside "
                    + "AddHeadlessTus, or pass the name of a declared endpoint to MapHeadlessTus."
            );
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public async Task should_reject_a_blank_endpoint_name_when_mapping(string name)
    {
        // given
        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddHeadlessTus(tus =>
            tus.UseStore(_DiskStore()).AddUploadEndpoint(options => options.MaxSize = 100)
        );
        await using var app = builder.Build();

        // when
        var act = () => app.MapHeadlessTus("/files", name);

        // then - the default endpoint has its own overload, so a blank name is a mistake, not a way to reach it
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public async Task should_omit_and_refuse_deferred_length_when_disabled()
    {
        // given
        var setup = new TusEndpointTestHostSetup
        {
            ConfigureTus = static (tus, store) =>
                tus.UseStore(store)
                    .AddUploadEndpoint(static options =>
                    {
                        options.MaxSize = 1000;
                        options.AllowDeferredLength = false;
                    }),
        };
        await using var host = await TusEndpointTestHost.StartAsync(setup, AbortToken);

        // when
        using var optionsRequest = new HttpRequestMessage(HttpMethod.Options, TusEndpointTestHost.Route);
        using var optionsResponse = await host.Client.SendAsync(optionsRequest, AbortToken);
        using var deferred = await host.CreateAsync(uploadLength: null);
        using var declared = await host.CreateAsync(uploadLength: 10);

        // then
        var extensions = optionsResponse.Headers.GetValues("Tus-Extension").Should().ContainSingle().Which.Split(',');
        extensions.Should().NotContain("creation-defer-length");
        deferred.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        declared.StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Fact]
    public async Task should_omit_creation_with_upload_and_ignore_inline_body_when_disabled()
    {
        // given
        var setup = new TusEndpointTestHostSetup
        {
            ConfigureTus = static (tus, store) =>
                tus.UseStore(store)
                    .AddUploadEndpoint(static options =>
                    {
                        options.MaxSize = 1000;
                        options.AllowCreationWithUpload = false;
                    }),
        };
        await using var host = await TusEndpointTestHost.StartAsync(setup, AbortToken);
        var content = "hello world"u8.ToArray();

        // when
        using var optionsRequest = new HttpRequestMessage(HttpMethod.Options, TusEndpointTestHost.Route);
        using var optionsResponse = await host.Client.SendAsync(optionsRequest, AbortToken);
        using var created = await host.CreateAsync(content.Length, configure: request =>
        {
            request.Content = new ByteArrayContent(content);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/offset+octet-stream");
        });

        // then - extension is not advertised and POST creates the upload without writing the inline bytes
        var extensions = optionsResponse.Headers.GetValues("Tus-Extension").Should().ContainSingle().Which.Split(',');
        extensions.Should().NotContain("creation-with-upload");
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        created.Headers.Contains("Upload-Offset").Should().BeFalse();

        using var head = await host.HeadAsync(created.Headers.Location!.ToString());
        head.Headers.GetValues("Upload-Offset").Should().ContainSingle().Which.Should().Be("0");
    }

    [Fact]
    public async Task should_mask_the_patch_path_in_hosting_logs_and_request_spans_and_skip_http_logging()
    {
        using var logs = new RecordingLoggerProvider();
        var trace = new RequestTrace();
        var setup = new TusEndpointTestHostSetup
        {
            ConfigureServices = services =>
            {
                services.AddLogging(builder => builder.AddProvider(logs));
                services.AddHttpLogging(options => options.LoggingFields = HttpLoggingFields.All);
                services.Insert(0, ServiceDescriptor.Singleton<IStartupFilter>(trace));
            },
            ConfigureMiddleware = static app => app.UseHttpLogging(),
        };
        await using var host = await TusEndpointTestHost.StartAsync(setup, AbortToken);
        const string httpLogger = "Microsoft.AspNetCore.HttpLogging.HttpLoggingMiddleware";
        using var control = await host.SendAsync(HttpMethod.Get, "/control");
        logs.Entries.Should().Contain(entry => entry.Category == httpLogger);
        var location = await host.CreateUploadAsync(3);
        logs.Clear();

        using var patched = await host.PatchAsync(location, [1, 2, 3], offset: 0);

        patched.StatusCode.Should().Be(HttpStatusCode.NoContent);
        trace.PatchPath.Should().Be("/files/***");
        var id = TusEndpointTestHost.FileIdOf(location);
        logs.Entries.Should().Contain(entry => entry.Message.Contains("/files/***", StringComparison.Ordinal));
        logs.Entries.Should().NotContain(entry => entry.Rendered.Contains(id, StringComparison.Ordinal));
        logs.Entries.Should().NotContain(entry => entry.Category == httpLogger);
    }

    // Seed the tag before the redaction filter, as server instrumentation does when a request starts.
    private sealed class RequestTrace : IStartupFilter
    {
        public string? PatchPath { get; private set; }

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) =>
            app =>
            {
                app.Use(
                    async (context, handle) =>
                    {
                        using var activity = new Activity("request").Start();
                        activity.SetTag("url.path", context.Request.Path.Value);
                        await handle(context);
                        if (HttpMethods.IsPatch(context.Request.Method))
                        {
                            PatchPath = activity.GetTagItem("url.path") as string;
                        }
                    }
                );
                next(app);
            };
    }

    [Fact]
    public async Task should_redact_only_file_segments_on_mapped_routes_and_disable_http_logging()
    {
        var setup = new TusEndpointTestHostSetup
        {
            Map = static endpoints =>
            {
                endpoints.MapGroup("/orgs/{org}").MapHeadlessTus("/files");
                endpoints.MapHeadlessTus("/other");
            },
        };
        await using var host = await TusEndpointTestHost.StartAsync(setup, AbortToken);
        ILogPathRedactor[] redactors = [.. host.Services.GetServices<ILogPathRedactor>()];
        ILogPathRedactor.RedactAny(redactors, "/orgs/acme/FILES/abc/").Should().Be("/orgs/acme/FILES/***");
        ILogPathRedactor.RedactAny(redactors, "/other/abc").Should().Be("/other/***");
        ILogPathRedactor.RedactAny(redactors, "/orgs/acme/files").Should().Be("/orgs/acme/files");
        ILogPathRedactor.RedactAny(redactors, "/other/abc/details").Should().Be("/other/abc/details");
        ILogPathRedactor.RedactAny(redactors, "/other-files/abc").Should().Be("/other-files/abc");

        var endpoints = host.Services.GetRequiredService<EndpointDataSource>().Endpoints;
        endpoints.Should().HaveCount(2);
        foreach (var endpoint in endpoints)
        {
            endpoint
                .Metadata.GetRequiredMetadata<HttpLoggingAttribute>()
                .LoggingFields.Should()
                .Be(HttpLoggingFields.None);
        }
    }

    [Fact]
    public async Task should_read_the_routes_again_when_the_first_read_fails()
    {
        // given
        var failing = new FailsOnceEndpointDataSource();
        var setup = new TusEndpointTestHostSetup
        {
            Map = endpoints =>
            {
                endpoints.DataSources.Add(failing);
                endpoints.MapHeadlessTus("/files");
            },
        };
        await using var host = await TusEndpointTestHost.StartAsync(setup, AbortToken);
        ILogPathRedactor[] redactors = [.. host.Services.GetServices<ILogPathRedactor>()];
        failing.HasFailed.Should().BeFalse("the redactor must be the first to read the endpoints");

        // when
        var first = ILogPathRedactor.RedactAny(redactors, "/files/abc");
        var second = ILogPathRedactor.RedactAny(redactors, "/files/abc");

        // then
        failing.HasFailed.Should().BeTrue();
        first.Should().Be("/files/abc");
        second.Should().Be("/files/***");
    }

    [Fact]
    public async Task should_follow_routes_mapped_after_the_first_read()
    {
        // given
        string? beforeMapping = null;
        var setup = new TusEndpointTestHostSetup
        {
            ConfigureMiddleware = app =>
                beforeMapping = ILogPathRedactor.RedactAny(
                    [.. app.ApplicationServices.GetServices<ILogPathRedactor>()],
                    "/files/abc"
                ),
        };

        // when
        await using var host = await TusEndpointTestHost.StartAsync(setup, AbortToken);
        ILogPathRedactor[] redactors = [.. host.Services.GetServices<ILogPathRedactor>()];

        // then
        beforeMapping.Should().Be("/files/abc");
        ILogPathRedactor.RedactAny(redactors, "/files/abc").Should().Be("/files/***");
    }

    [Fact]
    public async Task should_follow_routes_mapped_while_another_read_is_in_progress()
    {
        // given - a source that redacts a path each time routing rebuilds its endpoint list, as a traced call on
        // another thread can, so the redactor reads after the change is announced and before the new list is visible
        ILogPathRedactor[] redactors = [];
        var reads = new List<string>();
        var setup = new TusEndpointTestHostSetup
        {
            ConfigureMiddleware = app =>
            {
                redactors = [.. app.ApplicationServices.GetServices<ILogPathRedactor>()];
                reads.Add(ILogPathRedactor.RedactAny(redactors, "/files/abc"));
            },
            Map = endpoints =>
            {
                endpoints.DataSources.Add(
                    new CallbackEndpointDataSource(() => reads.Add(ILogPathRedactor.RedactAny(redactors, "/files/abc")))
                );
                endpoints.MapHeadlessTus("/files");
            },
        };

        // when
        await using var host = await TusEndpointTestHost.StartAsync(setup, AbortToken);

        // then
        // The third read is the one between the last change token and its list; fewer reads never reach the race.
        reads.Should().HaveCountGreaterThanOrEqualTo(3).And.OnlyContain(path => path == "/files/abc");
        ILogPathRedactor.RedactAny(redactors, "/files/abc").Should().Be("/files/***");
    }

    [Fact]
    public async Task should_enumerate_an_unchanged_endpoint_list_once()
    {
        // given
        await using var host = await TusEndpointTestHost.StartAsync(setup: null, AbortToken);
        var endpoints = new CountingEndpointList(host.Services.GetRequiredService<EndpointDataSource>().Endpoints);
        await using var services = new ServiceCollection()
            .AddSingleton<EndpointDataSource>(new FixedEndpointDataSource(endpoints))
            .BuildServiceProvider();
        ILogPathRedactor[] redactors = [new TusLogPathRedactor(services)];

        // when
        var first = ILogPathRedactor.RedactAny(redactors, "/files/abc");
        var second = ILogPathRedactor.RedactAny(redactors, "/files/def");

        // then
        first.Should().Be("/files/***");
        second.Should().Be("/files/***");
        endpoints.Enumerations.Should().Be(1);
    }

    private sealed class CallbackEndpointDataSource(Action onRead) : EndpointDataSource
    {
        public override IReadOnlyList<Microsoft.AspNetCore.Http.Endpoint> Endpoints
        {
            get
            {
                onRead();

                return [];
            }
        }

        public override IChangeToken GetChangeToken()
        {
            return new CancellationChangeToken(CancellationToken.None);
        }
    }

    private sealed class FixedEndpointDataSource(IReadOnlyList<Microsoft.AspNetCore.Http.Endpoint> endpoints)
        : EndpointDataSource
    {
        public override IReadOnlyList<Microsoft.AspNetCore.Http.Endpoint> Endpoints => endpoints;

        public override IChangeToken GetChangeToken()
        {
            return new CancellationChangeToken(CancellationToken.None);
        }
    }

    private sealed class CountingEndpointList(IReadOnlyList<Microsoft.AspNetCore.Http.Endpoint> endpoints)
        : IReadOnlyList<Microsoft.AspNetCore.Http.Endpoint>
    {
        public int Enumerations { get; private set; }

        public int Count => endpoints.Count;

        public Microsoft.AspNetCore.Http.Endpoint this[int index] => endpoints[index];

        public IEnumerator<Microsoft.AspNetCore.Http.Endpoint> GetEnumerator()
        {
            Enumerations++;

            return endpoints.GetEnumerator();
        }

        IEnumerator IEnumerable.GetEnumerator()
        {
            return GetEnumerator();
        }
    }

    /// <summary>Stands in for a read that races endpoint registration: the first read throws, later reads succeed.</summary>
    private sealed class FailsOnceEndpointDataSource : EndpointDataSource
    {
        public bool HasFailed { get; private set; }

        public override IReadOnlyList<Microsoft.AspNetCore.Http.Endpoint> Endpoints
        {
            get
            {
                if (HasFailed)
                {
                    return [];
                }

                HasFailed = true;

                throw new InvalidOperationException("Collection was modified; enumeration operation may not execute.");
            }
        }

        public override IChangeToken GetChangeToken()
        {
            return new CancellationChangeToken(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData("/files", "/api/files/")]
    [InlineData("/api/files", "/api/files/")]
    [InlineData("/app/files", "/api/app/files/")]
    public async Task should_apply_a_stripped_prefix_once_to_a_named_endpoint(string path, string expected)
    {
        var setup = new TusEndpointTestHostSetup
        {
            ConfigureTus = static (tus, store) =>
                tus.UseStore(store)
                    .AddUploadEndpoint("docs", static options =>
                    {
                        options.MaxSize = 100;
                        options.PublicPathPrefix = "/api/";
                    }),
            ConfigureMiddleware = static app => app.UsePathBase("/api").UsePathBase("/app"),
            Map = static endpoints => endpoints.MapHeadlessTus("/files", "docs"),
        };
        await using var host = await TusEndpointTestHost.StartAsync(setup, AbortToken);
        var location = await host.CreateUploadAsync(10, route: path);
        location.Should().Be(expected + TusEndpointTestHost.FileIdOf(location));
        ILogPathRedactor[] redactors = [.. host.Services.GetServices<ILogPathRedactor>()];
        ILogPathRedactor.RedactAny(redactors, location).Should().Be(expected + "***");
        ILogPathRedactor.RedactAny(redactors, path + "/abc").Should().Be(path + "/***");
    }

    [Fact]
    public async Task should_put_the_forwarded_prefix_into_the_created_location()
    {
        // given - a proxy that strips /api and says so in X-Forwarded-Prefix, which the host is told to honor
        var setup = new TusEndpointTestHostSetup
        {
            ConfigureMiddleware = static app =>
            {
                var forwarded = new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedPrefix };

                // The test server has no remote address to compare with a trusted proxy.
                forwarded.KnownProxies.Clear();
                forwarded.KnownIPNetworks.Clear();
                app.UseForwardedHeaders(forwarded);
            },
        };
        await using var host = await TusEndpointTestHost.StartAsync(setup, AbortToken);

        // when
        using var created = await host.SendAsync(HttpMethod.Post, TusEndpointTestHost.Route, static request =>
        {
            request.Headers.Add("Upload-Length", "10");
            request.Headers.Add("X-Forwarded-Prefix", "/api");
        });
        using var unforwarded = await host.CreateAsync(uploadLength: 10);

        // then - the client gets the URL it can reach through the proxy, and a direct request keeps its own
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        created.Headers.Location!.ToString().Should().StartWith("/api/files/");
        unforwarded.Headers.Location!.ToString().Should().StartWith("/files/");
    }

    [Fact]
    public async Task should_put_the_path_base_into_the_created_location()
    {
        // given - an application mounted under /api
        var setup = new TusEndpointTestHostSetup { ConfigureMiddleware = static app => app.UsePathBase("/api") };
        await using var host = await TusEndpointTestHost.StartAsync(setup, AbortToken);

        // when
        using var created = await host.SendAsync(HttpMethod.Post, "/api/files", static request =>
            request.Headers.Add("Upload-Length", "10")
        );

        // then
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        created.Headers.Location!.ToString().Should().StartWith("/api/files/");
    }

    private static DateTimeOffset _ExpiresAt(HttpResponseMessage response)
    {
        var value = response.Headers.GetValues("Upload-Expires").Should().ContainSingle().Which;

        return DateTimeOffset.ParseExact(value, "R", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
    }

    private sealed class LockedBodySizeFeature : IHttpMaxRequestBodySizeFeature
    {
        public bool IsReadOnly => true;

        public long? MaxRequestBodySize
        {
            get => 1;
            set => throw new InvalidOperationException("The body limit is read-only once the body is being read.");
        }
    }

    private sealed class HeldLockProvider : ITusFileLockProvider
    {
        public Task<ITusFileLock> AquireLock(string fileId)
        {
            return Task.FromResult<ITusFileLock>(new HeldLock());
        }

        private sealed class HeldLock : ITusFileLock
        {
            public Task<bool> Lock()
            {
                return Task.FromResult(false);
            }

            public Task ReleaseIfHeld()
            {
                return Task.CompletedTask;
            }
        }
    }
}
