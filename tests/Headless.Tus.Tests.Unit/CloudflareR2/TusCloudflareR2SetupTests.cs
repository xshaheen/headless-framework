// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using FluentValidation.TestHelper;
using Headless.Hosting;
using Headless.Testing.Tests;
using Headless.Tus;
using Headless.Tus.Internal;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute.ExceptionExtensions;
using tusdotnet.Interfaces;

namespace Tests.CloudflareR2;

public sealed class TusCloudflareR2SetupTests : TestBase
{
    private const int _MiB = 1024 * 1024;

    private readonly TusCloudflareR2StoreOptionsValidator _validator = new();

    private static TusCloudflareR2StoreOptions _ValidOptions() =>
        new()
        {
            AccountId = "acc123",
            AccessKeyId = "ak",
            SecretAccessKey = "sk",
            Bucket = "tus-uploads",
        };

    public static TheoryData<string> Overloads => ["configuration", "action", "action-with-provider"];

    private static void _RegisterR2(
        IServiceCollection services,
        string overload,
        Action<TusCloudflareR2StoreOptions>? customize = null
    )
    {
        services.AddHeadlessTus(tus =>
        {
            switch (overload)
            {
                case "configuration":
                    var configData = new Dictionary<string, string?>(StringComparer.Ordinal)
                    {
                        ["AccountId"] = "acc123",
                        ["AccessKeyId"] = "ak",
                        ["SecretAccessKey"] = "sk",
                        ["Bucket"] = "tus-uploads",
                        ["Provider"] = "Aws", // Must be ignored/overridden by UseCloudflareR2.
                    };
                    var config = new ConfigurationBuilder().AddInMemoryCollection(configData).Build();
                    tus.UseCloudflareR2(config);
                    break;
                case "action":
                    tus.UseCloudflareR2(options =>
                    {
                        options.AccountId = "acc123";
                        options.AccessKeyId = "ak";
                        options.SecretAccessKey = "sk";
                        options.Bucket = "tus-uploads";
                        customize?.Invoke(options);
                    });
                    break;
                default:
                    tus.UseCloudflareR2(
                        (options, _) =>
                        {
                            options.AccountId = "acc123";
                            options.AccessKeyId = "ak";
                            options.SecretAccessKey = "sk";
                            options.Bucket = "tus-uploads";
                            customize?.Invoke(options);
                        }
                    );
                    break;
            }
        });
    }

    #region Options defaults, endpoints, and validation

    [Fact]
    public void should_have_expected_defaults_and_pass_validation()
    {
        var options = _ValidOptions();

        options.Jurisdiction.Should().Be(TusCloudflareR2Jurisdiction.Default);
        options.EndpointUrl.Should().BeNull();
        options.Prefix.Should().Be("uploads/");
        options.PartSize.Should().Be(8 * _MiB);
        options.MaxPartSize.Should().Be(64 * _MiB);
        options.MaxConcurrentPartUploads.Should().Be(2);
        options.PartClaimWindow.Should().Be(64);
        options.MaxTailSegments.Should().Be(16);
        options.PersistTimeout.Should().Be(TimeSpan.FromSeconds(30));
        options.MultipartUploadLifetime.Should().BeNull();
        _validator.TestValidate(options).ShouldNotHaveAnyValidationErrors();
    }

    [Theory]
    [InlineData(TusCloudflareR2Jurisdiction.Default, null, "https://acc123.r2.cloudflarestorage.com")]
    [InlineData(TusCloudflareR2Jurisdiction.EuropeanUnion, null, "https://acc123.eu.r2.cloudflarestorage.com")]
    [InlineData(TusCloudflareR2Jurisdiction.FedRamp, null, "https://acc123.fedramp.r2.cloudflarestorage.com")]
    [InlineData(
        TusCloudflareR2Jurisdiction.EuropeanUnion,
        "https://{0}.custom.example.com/{literal}",
        "https://acc123.custom.example.com/{literal}"
    )]
    [InlineData(TusCloudflareR2Jurisdiction.Default, "   ", "https://acc123.r2.cloudflarestorage.com")]
    public void should_derive_effective_endpoint_url(
        TusCloudflareR2Jurisdiction jurisdiction,
        string? endpointUrl,
        string expected
    )
    {
        var options = _ValidOptions();
        options.Jurisdiction = jurisdiction;
        options.EndpointUrl = endpointUrl;

        options.GetEffectiveEndpointUrl().Should().Be(expected);
    }

    [Fact]
    public void should_reject_missing_credentials_and_bucket()
    {
        var result = _validator.TestValidate(new TusCloudflareR2StoreOptions());

        result.ShouldHaveValidationErrorFor(x => x.AccountId);
        result.ShouldHaveValidationErrorFor(x => x.AccessKeyId);
        result.ShouldHaveValidationErrorFor(x => x.SecretAccessKey);
        result.ShouldHaveValidationErrorFor(x => x.Bucket);
    }

    [Theory]
    [InlineData("not-a-url")]
    [InlineData("ftp://acc123.r2.cloudflarestorage.com")]
    [InlineData("http://localhost.example.com:9000")]
    [InlineData("http://192.0.2.10")]
    [InlineData("http://user@localhost")]
    [InlineData("https://user:pass@acc123.r2.cloudflarestorage.com")]
    [InlineData("https://acc123.r2.cloudflarestorage.com?x=1")]
    [InlineData("https://acc123.r2.cloudflarestorage.com#frag")]
    [InlineData("/relative/path")]
    public void should_reject_invalid_endpoint_url(string endpointUrl)
    {
        var options = _ValidOptions();
        options.EndpointUrl = endpointUrl;

        _validator.TestValidate(options).ShouldHaveValidationErrorFor(x => x.EndpointUrl);
    }

    [Theory]
    [InlineData("https://{0}.custom.example.com")]
    [InlineData("http://127.0.0.1:9000")]
    [InlineData("http://localhost:9000")]
    [InlineData("http://[::1]:9000")]
    [InlineData("")]
    [InlineData("   ")]
    public void should_accept_valid_or_blank_endpoint_url(string endpointUrl)
    {
        var options = _ValidOptions();
        options.EndpointUrl = endpointUrl;

        _validator.TestValidate(options).ShouldNotHaveValidationErrorFor(x => x.EndpointUrl);
    }

    [Theory]
    [InlineData("acc123\n")]
    [InlineData("acc123\r\n")]
    [InlineData("https://acc.r2.cloudflarestorage.com")]
    [InlineData("evil.example.com/")]
    [InlineData("acc@evil.example.com#")]
    [InlineData("acc.evil")]
    [InlineData("-acc")]
    [InlineData("acc-")]
    [InlineData("acc 123")]
    public void should_reject_malformed_account_id(string accountId)
    {
        var options = _ValidOptions();
        options.AccountId = accountId;

        _validator.TestValidate(options).ShouldHaveValidationErrorFor(x => x.AccountId);
    }

    [Theory]
    [InlineData("a")]
    [InlineData("acc-123")]
    [InlineData("0123456789abcdef0123456789abcdef")]
    public void should_accept_valid_account_id(string accountId)
    {
        var options = _ValidOptions();
        options.AccountId = accountId;

        _validator.TestValidate(options).ShouldNotHaveValidationErrorFor(x => x.AccountId);
    }

    [Fact]
    public void should_reject_max_part_size_above_limit()
    {
        var options = _ValidOptions();
        options.MaxPartSize = TusS3StoreOptions.MaxPartSizeLimit + 1;

        _validator.TestValidate(options).ShouldHaveValidationErrorFor(x => x.MaxPartSize);
    }

    [Fact]
    public void should_validate_jurisdiction_and_tus_store_limits()
    {
        var options = _ValidOptions();
        options.Jurisdiction = (TusCloudflareR2Jurisdiction)99;
        options.Prefix = "";
        options.PartSize = 1;
        options.MaxPartSize = 0;
        options.MaxConcurrentPartUploads = 0;
        options.PartClaimWindow = 251;
        options.MaxTailSegments = 0;
        options.PersistTimeout = TimeSpan.Zero;
        options.MultipartUploadLifetime = TimeSpan.Zero;

        var result = _validator.TestValidate(options);

        result.ShouldHaveValidationErrorFor(x => x.Jurisdiction);
        result.ShouldHaveValidationErrorFor(x => x.Prefix);
        result.ShouldHaveValidationErrorFor(x => x.PartSize);
        result.ShouldHaveValidationErrorFor(x => x.MaxPartSize);
        result.ShouldHaveValidationErrorFor(x => x.MaxConcurrentPartUploads);
        result.ShouldHaveValidationErrorFor(x => x.PartClaimWindow);
        result.ShouldHaveValidationErrorFor(x => x.MaxTailSegments);
        result.ShouldHaveValidationErrorFor(x => x.PersistTimeout);
        result.ShouldHaveValidationErrorFor(x => x.MultipartUploadLifetime);
    }

    #endregion

    #region Client holder and DI setup

    [Fact]
    public void client_holder_should_configure_r2_s3_client_and_dispose_once()
    {
        var options = _ValidOptions();
        options.Jurisdiction = TusCloudflareR2Jurisdiction.EuropeanUnion;

        using var holder = TusR2S3ClientHolder.Create(options);
        var config = holder.Client.Config.Should().BeOfType<AmazonS3Config>().Subject;

        config.ServiceURL.Should().Be("https://acc123.eu.r2.cloudflarestorage.com/");
        config.ForcePathStyle.Should().BeTrue();
        config.AuthenticationRegion.Should().Be("auto");
        config.RequestChecksumCalculation.Should().Be(RequestChecksumCalculation.WHEN_REQUIRED);
        config.ResponseChecksumValidation.Should().Be(ResponseChecksumValidation.WHEN_REQUIRED);

        var mockS3 = Substitute.For<IAmazonS3>();
        var mockHolder = new TusR2S3ClientHolder(mockS3);
        mockHolder.Dispose();
        mockHolder.Dispose();
        mockS3.Received(1).Dispose();
    }

    [Theory]
    [MemberData(nameof(Overloads))]
    public async Task should_register_r2_store_without_ambient_s3_and_force_r2_provider(string overload)
    {
        var services = new ServiceCollection();
        _RegisterR2(services, overload);
        // Attempt to override Provider back to Aws; PostConfigure must keep R2.
        services.Configure<TusS3StoreOptions>(o => o.Provider = TusS3Provider.Aws);

        await using var provider = services.BuildServiceProvider();

        // No ambient IAmazonS3 registered in DI.
        provider.GetService<IAmazonS3>().Should().BeNull();

        var store = provider.GetRequiredService<TusS3Store>();
        provider.GetRequiredService<ITusStore>().Should().BeSameAs(store);

        var s3Options = provider.GetRequiredService<IOptions<TusS3StoreOptions>>().Value;
        s3Options.Bucket.Should().Be("tus-uploads");
        s3Options.Provider.Should().Be(TusS3Provider.R2);
        s3Options.EffectiveMultipartUploadLifetime.Should().Be(TimeSpan.FromDays(7));
    }

    [Fact]
    public async Task should_project_all_store_options_and_dispose_holder_once_with_container()
    {
        var mockS3 = Substitute.For<IAmazonS3>();
        mockS3
            .ListObjectsV2Async(Arg.Any<ListObjectsV2Request>(), Arg.Any<CancellationToken>())
            .Returns(new ListObjectsV2Response { HttpStatusCode = HttpStatusCode.OK });

        var services = new ServiceCollection();
        services.AddSingleton(_ => new TusR2S3ClientHolder(mockS3));
        services.AddHeadlessTus(tus =>
            tus.UseCloudflareR2(options =>
            {
                options.AccountId = "acc123";
                options.AccessKeyId = "ak";
                options.SecretAccessKey = "sk";
                options.Bucket = "media-uploads";
                options.Prefix = "tus";
                options.PartSize = 10 * _MiB;
                options.MaxPartSize = 32 * _MiB;
                options.MaxConcurrentPartUploads = 4;
                options.PartClaimWindow = 32;
                options.MaxTailSegments = 8;
                options.PersistTimeout = TimeSpan.FromSeconds(15);
                options.MultipartUploadLifetime = TimeSpan.FromDays(3);
            })
        );

        await using (var provider = services.BuildServiceProvider())
        {
            var s3Options = provider.GetRequiredService<IOptions<TusS3StoreOptions>>().Value;
            s3Options.Bucket.Should().Be("media-uploads");
            s3Options.Prefix.Should().Be("tus");
            s3Options.Provider.Should().Be(TusS3Provider.R2);
            s3Options.PartSize.Should().Be(10 * _MiB);
            s3Options.MaxPartSize.Should().Be(32 * _MiB);
            s3Options.MaxConcurrentPartUploads.Should().Be(4);
            s3Options.PartClaimWindow.Should().Be(32);
            s3Options.MaxTailSegments.Should().Be(8);
            s3Options.PersistTimeout.Should().Be(TimeSpan.FromSeconds(15));
            s3Options.MultipartUploadLifetime.Should().Be(TimeSpan.FromDays(3));
            s3Options.EffectiveMultipartUploadLifetime.Should().Be(TimeSpan.FromDays(3));

            _ = provider.GetRequiredService<TusS3Store>();
            var provisioner = provider.GetServices<IResourceProvisioner>().Single();
            await provisioner.VerifyAsync(AbortToken);
        }

        await mockS3
            .Received(1)
            .ListObjectsV2Async(
                Arg.Is<ListObjectsV2Request>(r => r.BucketName == "media-uploads" && r.MaxKeys == 1),
                Arg.Any<CancellationToken>()
            );
        mockS3.Received(1).Dispose();
    }

    [Fact]
    public void should_reject_combining_use_s3_and_use_cloudflare_r2()
    {
        var services = new ServiceCollection();

        var act = () =>
            services.AddHeadlessTus(tus =>
            {
                tus.UseS3(o => o.Bucket = "a");
                tus.UseCloudflareR2(o =>
                {
                    o.AccountId = "acc";
                    o.AccessKeyId = "ak";
                    o.SecretAccessKey = "sk";
                    o.Bucket = "b";
                });
            });

        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void should_reject_combining_use_cloudflare_r2_then_use_s3()
    {
        var services = new ServiceCollection();

        var act = () =>
            services.AddHeadlessTus(tus =>
            {
                tus.UseCloudflareR2(o =>
                {
                    o.AccountId = "acc";
                    o.AccessKeyId = "ak";
                    o.SecretAccessKey = "sk";
                    o.Bucket = "b";
                });
                tus.UseS3(o => o.Bucket = "a");
            });

        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void should_throw_argument_null_for_null_arguments_on_all_overloads()
    {
        var services = new ServiceCollection();

        var actConfig = () => services.AddHeadlessTus(tus => tus.UseCloudflareR2((IConfiguration)null!));
        var actAction = () =>
            services.AddHeadlessTus(tus => tus.UseCloudflareR2((Action<TusCloudflareR2StoreOptions>)null!));
        var actActionWithProvider = () =>
            services.AddHeadlessTus(tus =>
                tus.UseCloudflareR2((Action<TusCloudflareR2StoreOptions, IServiceProvider>)null!)
            );

        actConfig.Should().Throw<ArgumentNullException>();
        actAction.Should().Throw<ArgumentNullException>();
        actActionWithProvider.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public async Task should_pass_service_provider_to_action_with_provider_overload()
    {
        var services = new ServiceCollection();
        services.AddSingleton(new BucketNameDependency("from-di-bucket"));
        services.AddHeadlessTus(tus =>
            tus.UseCloudflareR2(
                (options, sp) =>
                {
                    options.AccountId = "acc123";
                    options.AccessKeyId = "ak";
                    options.SecretAccessKey = "sk";
                    options.Bucket = sp.GetRequiredService<BucketNameDependency>().Bucket;
                }
            )
        );

        await using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IOptions<TusS3StoreOptions>>().Value.Bucket.Should().Be("from-di-bucket");
    }

    [Fact]
    public async Task should_ignore_ambient_s3_client_and_use_internal_r2_holder()
    {
        var ambientS3 = Substitute.For<IAmazonS3>();
        var r2S3 = Substitute.For<IAmazonS3>();
        r2S3.ListObjectsV2Async(Arg.Any<ListObjectsV2Request>(), Arg.Any<CancellationToken>())
            .Returns(new ListObjectsV2Response { HttpStatusCode = HttpStatusCode.OK });

        var services = new ServiceCollection();
        services.AddSingleton(ambientS3);
        services.AddSingleton(_ => new TusR2S3ClientHolder(r2S3));
        services.AddHeadlessTus(tus =>
            tus.UseCloudflareR2(options =>
            {
                options.AccountId = "acc123";
                options.AccessKeyId = "ak";
                options.SecretAccessKey = "sk";
                options.Bucket = "r2-uploads";
            })
        );

        await using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IAmazonS3>().Should().BeSameAs(ambientS3);
        var provisioner = provider.GetServices<IResourceProvisioner>().Single();
        await provisioner.VerifyAsync(AbortToken);

        await r2S3.Received(1)
            .ListObjectsV2Async(
                Arg.Is<ListObjectsV2Request>(r => r.BucketName == "r2-uploads" && r.MaxKeys == 1),
                AbortToken
            );
        await ambientS3.DidNotReceiveWithAnyArgs().ListObjectsV2Async(default!, Arg.Any<CancellationToken>());
    }

    [Fact]
    public void should_fail_resolution_for_invalid_r2_options()
    {
        var services = new ServiceCollection();
        services.AddHeadlessTus(tus => tus.UseCloudflareR2(_ => { }));
        using var provider = services.BuildServiceProvider();

        var act = () => provider.GetRequiredService<TusS3Store>();

        act.Should().Throw<OptionsValidationException>();
    }

    [Fact]
    public async Task should_fail_startup_validation_with_options_validation_exception_not_aggregate()
    {
        var services = new ServiceCollection();
        services.AddHeadlessTus(tus => tus.UseCloudflareR2(_ => { }));
        using var provider = services.BuildServiceProvider();

        var validator = provider.GetRequiredService<IAsyncStartupValidator>();
        var act = () => validator.ValidateAsync(AbortToken);

        await act.Should().ThrowExactlyAsync<OptionsValidationException>();
    }

    [Fact]
    public void should_mirror_every_tus_s3_store_option_except_provider()
    {
        var s3Props = typeof(TusS3StoreOptions)
            .GetProperties()
            .Where(p =>
                p.CanWrite
                && p.SetMethod is { IsPublic: true }
                && !string.Equals(p.Name, nameof(TusS3StoreOptions.Provider), StringComparison.Ordinal)
            )
            .Select(p => (p.Name, p.PropertyType))
            .ToArray();

        var r2Props = typeof(TusCloudflareR2StoreOptions)
            .GetProperties()
            .Where(p => p.CanWrite && p.SetMethod is { IsPublic: true })
            .ToDictionary(p => p.Name, p => p.PropertyType, StringComparer.Ordinal);

        foreach (var (name, propertyType) in s3Props)
        {
            r2Props.Should().ContainKey(name);
            r2Props[name].Should().Be(propertyType);
        }
    }

    private sealed record BucketNameDependency(string Bucket);

    #endregion

    #region R2-safe TusS3BucketProvisioner

    private static TusS3BucketProvisioner _CreateR2Provisioner(IAmazonS3 s3, string bucket = "r2-uploads")
    {
        var options = new TusS3StoreOptions
        {
            Bucket = bucket,
            Prefix = "uploads/",
            Provider = TusS3Provider.R2,
        };

        return new TusS3BucketProvisioner(s3, options, loggerFactory: null);
    }

    [Fact]
    public async Task r2_provision_verifies_existing_bucket_without_calling_put_bucket()
    {
        var s3 = Substitute.For<IAmazonS3>();
        s3.ListObjectsV2Async(Arg.Any<ListObjectsV2Request>(), Arg.Any<CancellationToken>())
            .Returns(new ListObjectsV2Response { HttpStatusCode = HttpStatusCode.OK });
        var provisioner = _CreateR2Provisioner(s3);

        await provisioner.ProvisionAsync(AbortToken);

        await s3.Received(1)
            .ListObjectsV2Async(
                Arg.Is<ListObjectsV2Request>(r => r.BucketName == "r2-uploads" && r.MaxKeys == 1),
                AbortToken
            );
        await s3.DidNotReceiveWithAnyArgs().PutBucketAsync(default(PutBucketRequest)!, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task r2_provision_throws_out_of_band_error_when_bucket_missing_without_put_bucket()
    {
        var s3 = Substitute.For<IAmazonS3>();
        s3.ListObjectsV2Async(Arg.Any<ListObjectsV2Request>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new AmazonS3Exception("NoSuchBucket") { StatusCode = HttpStatusCode.NotFound });
        var provisioner = _CreateR2Provisioner(s3);

        var act = () => provisioner.ProvisionAsync(AbortToken);

        await act.Should().ThrowAsync<ResourceProvisioningException>().WithMessage("*r2-uploads*out of band*");
        await s3.DidNotReceiveWithAnyArgs().PutBucketAsync(default(PutBucketRequest)!, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task r2_verify_maps_not_found_and_forbidden_to_actionable_provisioning_exceptions()
    {
        var s3NotFound = Substitute.For<IAmazonS3>();
        s3NotFound
            .ListObjectsV2Async(Arg.Any<ListObjectsV2Request>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new AmazonS3Exception("NoSuchBucket") { StatusCode = HttpStatusCode.NotFound });

        var notFoundAct = () => _CreateR2Provisioner(s3NotFound).VerifyAsync(AbortToken);
        await notFoundAct.Should().ThrowAsync<ResourceProvisioningException>().WithMessage("*r2-uploads*out of band*");

        var s3Forbidden = Substitute.For<IAmazonS3>();
        s3Forbidden
            .ListObjectsV2Async(Arg.Any<ListObjectsV2Request>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new AmazonS3Exception("AccessDenied") { StatusCode = HttpStatusCode.Forbidden });

        var forbiddenAct = () => _CreateR2Provisioner(s3Forbidden).VerifyAsync(AbortToken);
        await forbiddenAct
            .Should()
            .ThrowAsync<ResourceProvisioningException>()
            .WithMessage("*Access denied*r2-uploads*Object Read & Write*");
    }

    [Fact]
    public async Task r2_get_status_reports_exists_missing_and_maps_forbidden()
    {
        var s3Exists = Substitute.For<IAmazonS3>();
        s3Exists
            .ListObjectsV2Async(Arg.Any<ListObjectsV2Request>(), Arg.Any<CancellationToken>())
            .Returns(new ListObjectsV2Response { HttpStatusCode = HttpStatusCode.OK });
        var existsStatus = await _CreateR2Provisioner(s3Exists).GetStatusAsync(AbortToken);
        existsStatus.Should().Contain(new KeyValuePair<string, string>("bucket", "exists"));

        var s3Missing = Substitute.For<IAmazonS3>();
        s3Missing
            .ListObjectsV2Async(Arg.Any<ListObjectsV2Request>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new AmazonS3Exception("NoSuchBucket") { StatusCode = HttpStatusCode.NotFound });
        var missingStatus = await _CreateR2Provisioner(s3Missing).GetStatusAsync(AbortToken);
        missingStatus.Should().Contain(new KeyValuePair<string, string>("bucket", "missing"));

        var s3Forbidden = Substitute.For<IAmazonS3>();
        s3Forbidden
            .ListObjectsV2Async(Arg.Any<ListObjectsV2Request>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new AmazonS3Exception("AccessDenied") { StatusCode = HttpStatusCode.Forbidden });
        var forbiddenAct = () => _CreateR2Provisioner(s3Forbidden).GetStatusAsync(AbortToken);
        await forbiddenAct
            .Should()
            .ThrowAsync<ResourceProvisioningException>()
            .WithMessage("*Access denied*r2-uploads*Object Read & Write*");
    }

    [Fact]
    public async Task r2_provision_purge_and_delete_map_forbidden_to_provisioning_exception()
    {
        var inner = new AmazonS3Exception("AccessDenied") { StatusCode = HttpStatusCode.Forbidden };
        var s3 = Substitute.For<IAmazonS3>();
        s3.ListObjectsV2Async(Arg.Any<ListObjectsV2Request>(), Arg.Any<CancellationToken>()).ThrowsAsync(inner);
        var provisioner = _CreateR2Provisioner(s3);

        var provisionEx = (
            await FluentActions
                .Awaiting(() => provisioner.ProvisionAsync(AbortToken))
                .Should()
                .ThrowAsync<ResourceProvisioningException>()
                .WithMessage("*Access denied*r2-uploads*")
        ).Which;
        provisionEx.InnerException.Should().BeSameAs(inner);

        var purgeEx = (
            await FluentActions
                .Awaiting(() => provisioner.PurgeAsync(AbortToken))
                .Should()
                .ThrowAsync<ResourceProvisioningException>()
                .WithMessage("*Access denied*r2-uploads*")
        ).Which;
        purgeEx.InnerException.Should().BeSameAs(inner);

        var deleteEx = (
            await FluentActions
                .Awaiting(() => provisioner.DeleteAsync(AbortToken))
                .Should()
                .ThrowAsync<ResourceProvisioningException>()
                .WithMessage("*Access denied*r2-uploads*")
        ).Which;
        deleteEx.InnerException.Should().BeSameAs(inner);
    }

    [Fact]
    public async Task r2_purge_deletes_store_objects_and_preserves_foreign_objects()
    {
        var s3 = Substitute.For<IAmazonS3>();
        s3.ListObjectsV2Async(
                Arg.Is<ListObjectsV2Request>(r => r.Prefix == null && r.MaxKeys == 1),
                Arg.Any<CancellationToken>()
            )
            .Returns(new ListObjectsV2Response { HttpStatusCode = HttpStatusCode.OK });
        s3.ListObjectsV2Async(
                Arg.Is<ListObjectsV2Request>(r => r.Prefix == "uploads/.tus-completed/"),
                Arg.Any<CancellationToken>()
            )
            .Returns(
                new ListObjectsV2Response
                {
                    HttpStatusCode = HttpStatusCode.OK,
                    S3Objects = [new S3Object { Key = "uploads/.tus-completed/file1" }],
                }
            );
        s3.ListObjectsV2Async(
                Arg.Is<ListObjectsV2Request>(r => r.Prefix == "uploads/.tus/"),
                Arg.Any<CancellationToken>()
            )
            .Returns(new ListObjectsV2Response { HttpStatusCode = HttpStatusCode.OK, S3Objects = [] });
        s3.ListObjectsV2Async(
                Arg.Is<ListObjectsV2Request>(r => r.Prefix == "uploads/.tus-expiring/"),
                Arg.Any<CancellationToken>()
            )
            .Returns(
                new ListObjectsV2Response
                {
                    HttpStatusCode = HttpStatusCode.OK,
                    S3Objects = [new S3Object { Key = "uploads/.tus-expiring/20260101000000/file1" }],
                }
            );

        var deletedKeys = new List<string>();
        s3.DeleteObjectsAsync(Arg.Any<DeleteObjectsRequest>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                deletedKeys.AddRange(ci.Arg<DeleteObjectsRequest>().Objects.Select(o => o.Key));

                return new DeleteObjectsResponse { HttpStatusCode = HttpStatusCode.OK };
            });

        await _CreateR2Provisioner(s3).PurgeAsync(AbortToken);

        deletedKeys
            .Should()
            .BeEquivalentTo([
                "uploads/file1",
                "uploads/.tus-completed/file1",
                "uploads/.tus-expiring/20260101000000/file1",
            ]);
        await s3.DidNotReceiveWithAnyArgs()
            .DeleteBucketAsync(default(DeleteBucketRequest)!, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(TusS3Provider.Aws)]
    [InlineData(TusS3Provider.S3Compatible)]
    public async Task non_r2_provider_propagates_raw_forbidden_s3_exception(TusS3Provider provider)
    {
        var inner = new AmazonS3Exception("AccessDenied") { StatusCode = HttpStatusCode.Forbidden };
        var s3 = Substitute.For<IAmazonS3>();
        s3.ListObjectsV2Async(Arg.Any<ListObjectsV2Request>(), Arg.Any<CancellationToken>()).ThrowsAsync(inner);
        var options = new TusS3StoreOptions
        {
            Bucket = "s3-uploads",
            Prefix = "uploads/",
            Provider = provider,
        };
        var provisioner = new TusS3BucketProvisioner(s3, options, loggerFactory: null);

        var act = () => provisioner.VerifyAsync(AbortToken);

        var ex = (await act.Should().ThrowAsync<AmazonS3Exception>()).Which;
        ex.Should().BeSameAs(inner);
    }

    [Fact]
    public async Task r2_delete_purges_store_objects_and_skips_delete_bucket()
    {
        var s3 = Substitute.For<IAmazonS3>();
        s3.ListObjectsV2Async(
                Arg.Is<ListObjectsV2Request>(r => r.Prefix == null && r.MaxKeys == 1),
                Arg.Any<CancellationToken>()
            )
            .Returns(new ListObjectsV2Response { HttpStatusCode = HttpStatusCode.OK });
        s3.ListObjectsV2Async(
                Arg.Is<ListObjectsV2Request>(r => r.Prefix == "uploads/.tus-completed/"),
                Arg.Any<CancellationToken>()
            )
            .Returns(
                new ListObjectsV2Response
                {
                    HttpStatusCode = HttpStatusCode.OK,
                    S3Objects = [new S3Object { Key = "uploads/.tus-completed/file1" }],
                }
            );
        s3.ListObjectsV2Async(
                Arg.Is<ListObjectsV2Request>(r => r.Prefix == "uploads/.tus/"),
                Arg.Any<CancellationToken>()
            )
            .Returns(
                new ListObjectsV2Response
                {
                    HttpStatusCode = HttpStatusCode.OK,
                    S3Objects = [new S3Object { Key = "uploads/.tus/file2/info" }],
                }
            );
        s3.ListObjectsV2Async(
                Arg.Is<ListObjectsV2Request>(r => r.Prefix == "uploads/.tus-expiring/"),
                Arg.Any<CancellationToken>()
            )
            .Returns(new ListObjectsV2Response { HttpStatusCode = HttpStatusCode.OK, S3Objects = [] });

        var deletedKeys = new List<string>();
        s3.DeleteObjectsAsync(Arg.Any<DeleteObjectsRequest>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var req = ci.Arg<DeleteObjectsRequest>();
                deletedKeys.AddRange(req.Objects.Select(o => o.Key));

                return new DeleteObjectsResponse { HttpStatusCode = HttpStatusCode.OK };
            });

        var provisioner = _CreateR2Provisioner(s3);

        await provisioner.DeleteAsync(AbortToken);

        deletedKeys
            .Should()
            .BeEquivalentTo([
                "uploads/file1",
                "uploads/.tus-completed/file1",
                "uploads/file2",
                "uploads/.tus/file2/info",
            ]);
        await s3.DidNotReceiveWithAnyArgs()
            .DeleteBucketAsync(default(DeleteBucketRequest)!, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task r2_delete_is_noop_when_bucket_is_missing()
    {
        var s3 = Substitute.For<IAmazonS3>();
        s3.ListObjectsV2Async(Arg.Any<ListObjectsV2Request>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new AmazonS3Exception("NoSuchBucket") { StatusCode = HttpStatusCode.NotFound });

        await _CreateR2Provisioner(s3).DeleteAsync(AbortToken);

        await s3.DidNotReceiveWithAnyArgs().DeleteObjectsAsync(default!, Arg.Any<CancellationToken>());
        await s3.DidNotReceiveWithAnyArgs()
            .DeleteBucketAsync(default(DeleteBucketRequest)!, Arg.Any<CancellationToken>());
    }

    [Fact]
    public void should_reject_r2_persist_timeout_and_multipart_upload_lifetime_above_maximum()
    {
        var validator = new TusCloudflareR2StoreOptionsValidator();
        var options = new TusCloudflareR2StoreOptions
        {
            AccountId = "0123456789abcdef0123456789abcdef",
            AccessKeyId = "key",
            SecretAccessKey = "secret",
            Bucket = "uploads-bucket",
            PersistTimeout = TimeSpan.FromDays(60),
            MultipartUploadLifetime = TimeSpan.MaxValue,
        };

        var result = validator.Validate(options);

        result.IsValid.Should().BeFalse();
        result
            .Errors.Should()
            .Contain(e =>
                string.Equals(
                    e.PropertyName,
                    nameof(TusCloudflareR2StoreOptions.PersistTimeout),
                    StringComparison.Ordinal
                )
            );
        result
            .Errors.Should()
            .Contain(e =>
                string.Equals(
                    e.PropertyName,
                    nameof(TusCloudflareR2StoreOptions.MultipartUploadLifetime),
                    StringComparison.Ordinal
                )
            );
    }

    #endregion
}
