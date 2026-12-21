// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Headless.Testing.Tests;
using Headless.Tus;
using Microsoft.AspNetCore.Builder;

namespace Tests.Endpoint;

/// <summary>
/// The endpoint's own refusals of a creating request are worded in the request's culture, as the host's request
/// localization resolves it, while the status a client branches on stays the same in every culture.
/// </summary>
public sealed class TusRefusalLocalizationTests : TestBase
{
    private static TusEndpointTestHostSetup _Endpoint(Action<TusUploadEndpointOptions> configure)
    {
        return new TusEndpointTestHostSetup
        {
            ConfigureTus = (tus, store) =>
                tus.UseStore(store)
                    .AddUploadEndpoint(options =>
                    {
                        options.MaxSize = 100;
                        configure(options);
                    }),
            ConfigureMiddleware = static app =>
                app.UseRequestLocalization(static localization =>
                    localization
                        .SetDefaultCulture("en")
                        .AddSupportedCultures("en", "ar", "ar-EG")
                        .AddSupportedUICultures("en", "ar", "ar-EG")
                ),
        };
    }

    private static string _Metadata(string key, string value)
    {
        return $"{key} {Convert.ToBase64String(Encoding.UTF8.GetBytes(value))}";
    }

    private static async Task _ShouldBeRefusedAsync(
        HttpResponseMessage response,
        HttpStatusCode status,
        string message,
        CancellationToken cancellationToken
    )
    {
        response.StatusCode.Should().Be(status);
        response.Headers.GetValues("Tus-Resumable").Should().ContainSingle().Which.Should().Be("1.0.0");
        (await response.Content.ReadAsStringAsync(cancellationToken)).Should().Be(message);
    }

    [Theory]
    [InlineData("en", "The content type \"application/pdf\" is not allowed.")]
    [InlineData("ar", "نوع المحتوى \"application/pdf\" غير مسموح به.")]
    [InlineData("ar-EG", "نوع المحتوى \"application/pdf\" مش مسموح بيه.")]
    public async Task should_word_the_disallowed_content_type_refusal_in_the_request_culture(
        string culture,
        string message
    )
    {
        // given
        await using var host = await TusEndpointTestHost.StartAsync(
            _Endpoint(static options => options.AllowedContentTypes.Add("image/png")),
            AbortToken
        );

        // when
        using var response = await host.CreateAsync(
            uploadLength: 10,
            _Metadata("filetype", "application/pdf"),
            configure: request => request.Headers.AcceptLanguage.ParseAdd(culture)
        );

        // then
        await _ShouldBeRefusedAsync(response, HttpStatusCode.UnsupportedMediaType, message, AbortToken);
    }

    [Theory]
    [InlineData("en", "The upload declares 101 bytes, which is more than the 100 bytes the endpoint allows.")]
    [InlineData("ar", "يعلن الرفع أن حجمه 101 بايت، وهذا أكبر من الحد الذي تسمح به نقطة النهاية وهو 100 بايت.")]
    [InlineData("ar-EG", "الرفع بيقول إن حجمه 101 بايت، وده أكبر من الحد اللي نقطة النهاية بتسمح بيه وهو 100 بايت.")]
    public async Task should_word_the_oversize_refusal_in_the_request_culture(string culture, string message)
    {
        // given
        await using var host = await TusEndpointTestHost.StartAsync(_Endpoint(static _ => { }), AbortToken);

        // when
        using var response = await host.CreateAsync(uploadLength: 101, configure: request =>
            request.Headers.AcceptLanguage.ParseAdd(culture)
        );

        // then
        await _ShouldBeRefusedAsync(response, HttpStatusCode.RequestEntityTooLarge, message, AbortToken);
        Directory.EnumerateFileSystemEntries(host.Directory).Should().BeEmpty();
    }

    [Theory]
    [InlineData("en", "The upload must carry a value in the metadata field \"album\".")]
    [InlineData("ar", "يجب أن يحمل الرفع قيمة في حقل البيانات الوصفية \"album\".")]
    [InlineData("ar-EG", "لازم الرفع يكون فيه قيمة في حقل البيانات الوصفية \"album\".")]
    public async Task should_word_the_missing_metadata_refusal_in_the_request_culture(string culture, string message)
    {
        // given
        await using var host = await TusEndpointTestHost.StartAsync(
            _Endpoint(static options => options.RequiredMetadata.Add("album")),
            AbortToken
        );

        // when
        using var response = await host.CreateAsync(
            uploadLength: 10,
            _Metadata("filename", "cat.png"),
            configure: request => request.Headers.AcceptLanguage.ParseAdd(culture)
        );

        // then
        await _ShouldBeRefusedAsync(response, HttpStatusCode.BadRequest, message, AbortToken);
    }

    [Fact]
    public async Task should_refuse_an_oversize_upload_from_an_unauthenticated_caller_as_unauthenticated()
    {
        // given
        await using var host = await TusEndpointTestHost.StartAsync(_Endpoint(static _ => { }), AbortToken);
        host.User = null;

        // when
        using var response = await host.CreateAsync(uploadLength: 101);

        // then - the endpoint's limit is not told to a caller it would not let upload anything
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }
}
