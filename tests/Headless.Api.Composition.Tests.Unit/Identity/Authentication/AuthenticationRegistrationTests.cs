// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api.Identity;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests.Identity.Authentication;

public sealed class AuthenticationRegistrationTests
{
    [Fact]
    public async Task should_register_custom_api_key_scheme_options_and_transient_store()
    {
        // given
        IServiceCollection services = new ServiceCollection();

        // when
        services
            .AddAuthentication()
            .AddApiKey<RegistrationUser, string, RegistrationApiKeyStore>("PartnerKey", "Partner API key", options =>
            {
                options.ApiKeyHeaderName = "X-Partner-Key";
                options.AllowApiKeyInQueryString = true;
                options.ApiKeyParamName = "partner_key";
            });
        await using var provider = services.BuildServiceProvider();

        // then
        var scheme = await provider.GetRequiredService<IAuthenticationSchemeProvider>().GetSchemeAsync("PartnerKey");
        var options = provider
            .GetRequiredService<IOptionsMonitor<ApiKeyAuthenticationSchemeOptions>>()
            .Get("PartnerKey");
        scheme.Should().NotBeNull();
        scheme!.DisplayName.Should().Be("Partner API key");
        scheme.HandlerType.Should().Be<ApiKeyAuthenticationHandler<RegistrationUser, string>>();
        options.ApiKeyHeaderName.Should().Be("X-Partner-Key");
        options.AllowApiKeyInQueryString.Should().BeTrue();
        options.ApiKeyParamName.Should().Be("partner_key");
        provider
            .GetRequiredKeyedService<IApiKeyStore<RegistrationUser, string>>("PartnerKey")
            .Should()
            .BeOfType<RegistrationApiKeyStore>();
        provider
            .GetRequiredKeyedService<IApiKeyStore<RegistrationUser, string>>("PartnerKey")
            .Should()
            .NotBeSameAs(provider.GetRequiredKeyedService<IApiKeyStore<RegistrationUser, string>>("PartnerKey"));
        provider.GetService<IApiKeyStore<RegistrationUser, string>>().Should().BeNull();
    }

    [Fact]
    public async Task should_register_basic_scheme_with_defaults_and_custom_options()
    {
        // given
        IServiceCollection services = new ServiceCollection();

        // when
        services
            .AddAuthentication()
            .AddBasicScheme<RegistrationUser, string>(configureOptions: options =>
                options.ClaimsIssuer = "InternalBasic"
            );
        await using var provider = services.BuildServiceProvider();

        // then
        var scheme = await provider
            .GetRequiredService<IAuthenticationSchemeProvider>()
            .GetSchemeAsync(BasicAuthenticationOptions.DefaultScheme);
        var options = provider
            .GetRequiredService<IOptionsMonitor<BasicAuthenticationOptions>>()
            .Get(BasicAuthenticationOptions.DefaultScheme);
        scheme.Should().NotBeNull();
        scheme!.DisplayName.Should().Be(BasicAuthenticationOptions.DefaultScheme);
        scheme.HandlerType.Should().Be<BasicAuthenticationHandler<RegistrationUser, string>>();
        options.ClaimsIssuer.Should().Be("InternalBasic");
    }

    [Fact]
    public async Task should_replace_the_stock_scheme_provider_with_the_dynamic_one()
    {
        // given
        IServiceCollection services = new ServiceCollection();

        // when
        services.AddAuthentication().AddBasicScheme<RegistrationUser, string>();
        await using var provider = services.BuildServiceProvider();

        // then
        provider
            .GetRequiredService<IAuthenticationSchemeProvider>()
            .Should()
            .BeOfType<DynamicAuthenticationSchemeProvider>();
    }

    [Fact]
    public async Task should_keep_a_scheme_provider_the_application_registered_before_the_header_schemes()
    {
        // given - the provider used to be replaced unconditionally, so the outcome depended on call order
        IServiceCollection services = new ServiceCollection();
        services.AddAuthentication();
        services.AddSingleton<IAuthenticationSchemeProvider, CustomSchemeProvider>();

        // when
        services
            .AddAuthentication()
            .AddBasicScheme<RegistrationUser, string>()
            .AddApiKey<RegistrationUser, string, RegistrationApiKeyStore>();
        await using var provider = services.BuildServiceProvider();

        // then
        provider.GetRequiredService<IAuthenticationSchemeProvider>().Should().BeOfType<CustomSchemeProvider>();
    }

    [Fact]
    public async Task should_isolate_api_key_stores_per_scheme_when_multiple_schemes_are_registered()
    {
        // given
        var primaryUser = new RegistrationUser { Id = "primary-user", UserName = "primary" };
        var partnerUser = new RegistrationUser { Id = "partner-user", UserName = "partner" };

        var userStore = Substitute.For<IUserStore<RegistrationUser>>();
        userStore
            .GetUserIdAsync(Arg.Any<RegistrationUser>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<RegistrationUser>().Id);
        userStore
            .GetUserNameAsync(Arg.Any<RegistrationUser>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<RegistrationUser>().UserName);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(userStore);
        services.AddSingleton(new PrimaryUserHolder(primaryUser));
        services.AddSingleton(new PartnerUserHolder(partnerUser));
        services.AddIdentityCore<RegistrationUser>().AddSignInManager();
        services
            .AddAuthentication()
            .AddApiKey<RegistrationUser, string, PrimaryApiKeyStore>()
            .AddApiKey<RegistrationUser, string, PartnerApiKeyStore>("PartnerKey", configureOptions: options =>
                options.ApiKeyHeaderName = "X-Partner-Key"
            );

        await using var provider = services.BuildServiceProvider();

        // when
        var primaryResult = await _AuthenticateAsync(provider, request => request.Headers["X-API-Key"] = "primary-key");
        var partnerResult = await _AuthenticateAsync(provider, request =>
            request.Headers["X-Partner-Key"] = "partner-key"
        );
        var crossSchemeResult = await _AuthenticateAsync(
            provider,
            request => request.Headers["X-API-Key"] = "partner-key",
            ApiKeyAuthenticationSchemeOptions.DefaultScheme
        );

        // then
        primaryResult.Succeeded.Should().BeTrue();
        primaryResult.Ticket!.AuthenticationScheme.Should().Be(ApiKeyAuthenticationSchemeOptions.DefaultScheme);
        primaryResult.Principal!.Identity!.Name.Should().Be("primary");

        partnerResult.Succeeded.Should().BeTrue();
        partnerResult.Ticket!.AuthenticationScheme.Should().Be("PartnerKey");
        partnerResult.Principal!.Identity!.Name.Should().Be("partner");

        crossSchemeResult.Succeeded.Should().BeFalse();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("X-Bad Header")]
    [InlineData("X-Bad:Header")]
    public async Task should_fail_api_key_options_validation_when_header_name_is_invalid(string? headerName)
    {
        // given
        IServiceCollection services = new ServiceCollection();
        services
            .AddAuthentication()
            .AddApiKey<RegistrationUser, string, RegistrationApiKeyStore>(configureOptions: options =>
                options.ApiKeyHeaderName = headerName!
            );
        await using var provider = services.BuildServiceProvider();

        // when
        var act = () =>
            provider
                .GetRequiredService<IOptionsMonitor<ApiKeyAuthenticationSchemeOptions>>()
                .Get(ApiKeyAuthenticationSchemeOptions.DefaultScheme);

        // then
        act.Should().Throw<OptionsValidationException>();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task should_fail_api_key_options_validation_when_query_string_enabled_and_param_name_is_blank(
        string? paramName
    )
    {
        // given
        IServiceCollection services = new ServiceCollection();
        services
            .AddAuthentication()
            .AddApiKey<RegistrationUser, string, RegistrationApiKeyStore>(configureOptions: options =>
            {
                options.AllowApiKeyInQueryString = true;
                options.ApiKeyParamName = paramName!;
            });
        await using var provider = services.BuildServiceProvider();

        // when
        var act = () =>
            provider
                .GetRequiredService<IOptionsMonitor<ApiKeyAuthenticationSchemeOptions>>()
                .Get(ApiKeyAuthenticationSchemeOptions.DefaultScheme);

        // then
        act.Should().Throw<OptionsValidationException>();
    }

    [Fact]
    public async Task should_allow_blank_api_key_param_name_when_query_string_is_disabled()
    {
        // given
        IServiceCollection services = new ServiceCollection();
        services
            .AddAuthentication()
            .AddApiKey<RegistrationUser, string, RegistrationApiKeyStore>(configureOptions: options =>
            {
                options.AllowApiKeyInQueryString = false;
                options.ApiKeyParamName = "";
            });
        await using var provider = services.BuildServiceProvider();

        // when
        var options = provider
            .GetRequiredService<IOptionsMonitor<ApiKeyAuthenticationSchemeOptions>>()
            .Get(ApiKeyAuthenticationSchemeOptions.DefaultScheme);

        // then
        options.AllowApiKeyInQueryString.Should().BeFalse();
    }

    private static async Task<AuthenticateResult> _AuthenticateAsync(
        IServiceProvider provider,
        Action<HttpRequest> configureRequest,
        string? scheme = null
    )
    {
        await using var scope = provider.CreateAsyncScope();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        provider.GetRequiredService<IHttpContextAccessor>().HttpContext = context;
        configureRequest(context.Request);

        return await context.AuthenticateAsync(scheme);
    }

    private sealed class CustomSchemeProvider(IOptions<AuthenticationOptions> options)
        : AuthenticationSchemeProvider(options);

    public sealed class RegistrationUser : IdentityUser<string>;

    private sealed record PrimaryUserHolder(RegistrationUser User);

    private sealed record PartnerUserHolder(RegistrationUser User);

    private sealed class PrimaryApiKeyStore(PrimaryUserHolder holder) : IApiKeyStore<RegistrationUser, string>
    {
        public ValueTask<RegistrationUser?> GetActiveApiKeyUserAsync(
            string apiKey,
            CancellationToken cancellationToken = default
        )
        {
            return ValueTask.FromResult(
                string.Equals(apiKey, "primary-key", StringComparison.Ordinal) ? holder.User : null
            );
        }
    }

    private sealed class PartnerApiKeyStore(PartnerUserHolder holder) : IApiKeyStore<RegistrationUser, string>
    {
        public ValueTask<RegistrationUser?> GetActiveApiKeyUserAsync(
            string apiKey,
            CancellationToken cancellationToken = default
        )
        {
            return ValueTask.FromResult(
                string.Equals(apiKey, "partner-key", StringComparison.Ordinal) ? holder.User : null
            );
        }
    }

    private sealed class RegistrationApiKeyStore : IApiKeyStore<RegistrationUser, string>
    {
        public ValueTask<RegistrationUser?> GetActiveApiKeyUserAsync(
            string apiKey,
            CancellationToken cancellationToken = default
        )
        {
            return ValueTask.FromResult<RegistrationUser?>(null);
        }
    }
}
