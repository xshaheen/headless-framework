// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests.Identity.TokenProviders;

public sealed class IdentityBuilderExtensionsRegistrationTests
{
    [Fact]
    public void should_register_configured_password_reset_code_as_identity_default()
    {
        // given
        IServiceCollection services = new ServiceCollection();
        var identity = services.AddIdentityCore<RegistrationTokenUser>();

        // when
        identity.AddPasswordResetCodeProvider<RegistrationTokenUser>(options =>
        {
            options.Name = "ShortResetCode";
            options.Timestep = TimeSpan.FromSeconds(45);
            options.Variance = 1;
            options.HashMode = TotpHashMode.Sha256;
        });
        using var provider = services.BuildServiceProvider();

        // then
        var identityOptions = provider.GetRequiredService<IOptions<IdentityOptions>>().Value;
        var providerOptions = provider.GetRequiredService<IOptions<PasswordResetCodeProviderOptions>>().Value;
        identityOptions.Tokens.PasswordResetTokenProvider.Should().Be("ShortResetCode");
        identityOptions
            .Tokens.ProviderMap["ShortResetCode"]
            .ProviderType.Should()
            .Be<PasswordResetCodeProvider<RegistrationTokenUser>>();
        providerOptions.Timestep.Should().Be(TimeSpan.FromSeconds(45));
        providerOptions.Variance.Should().Be(1);
        providerOptions.HashMode.Should().Be(TotpHashMode.Sha256);
        services.Should().ContainSingle(descriptor => descriptor.ServiceType == typeof(TotpRfc6238Generator));
    }

    [Fact]
    public void should_register_configured_email_confirmation_token_as_identity_default()
    {
        // given
        IServiceCollection services = new ServiceCollection();
        var identity = services.AddIdentityCore<RegistrationTokenUser>();

        // when
        identity.AddEmailConfirmationTokenProvider<RegistrationTokenUser>(options =>
        {
            options.Name = "EmailLink";
            options.TokenLifespan = TimeSpan.FromMinutes(20);
        });
        using var provider = services.BuildServiceProvider();

        // then
        var identityOptions = provider.GetRequiredService<IOptions<IdentityOptions>>().Value;
        var providerOptions = provider.GetRequiredService<IOptions<EmailConfirmationTokenProviderOptions>>().Value;
        identityOptions.Tokens.EmailConfirmationTokenProvider.Should().Be("EmailLink");
        identityOptions
            .Tokens.ProviderMap["EmailLink"]
            .ProviderType.Should()
            .Be<EmailConfirmationTokenProvider<RegistrationTokenUser>>();
        providerOptions.TokenLifespan.Should().Be(TimeSpan.FromMinutes(20));
    }

    [Fact]
    public void should_keep_totp_generator_singleton_when_both_code_providers_are_registered()
    {
        // given
        IServiceCollection services = new ServiceCollection();
        var identity = services.AddIdentityCore<RegistrationTokenUser>();

        // when
        identity.AddPasswordResetCodeProvider<RegistrationTokenUser>(null);
        identity.AddEmailConfirmationCodeProvider<RegistrationTokenUser>(null);

        // then
        services.Should().ContainSingle(descriptor => descriptor.ServiceType == typeof(TotpRfc6238Generator));
    }

    [Fact]
    public void should_resolve_code_providers_without_a_separate_time_provider_registration()
    {
        // given — a host without AddAuthentication or AddHeadless registers only Identity and the code providers
        IServiceCollection services = new ServiceCollection();
        services
            .AddIdentityCore<RegistrationTokenUser>()
            .AddPasswordResetCodeProvider<RegistrationTokenUser>(null)
            .AddEmailConfirmationCodeProvider<RegistrationTokenUser>(null);
        using var provider = services.BuildServiceProvider();

        // when
        var passwordReset = provider.GetRequiredService<PasswordResetCodeProvider<RegistrationTokenUser>>();
        var emailConfirmation = provider.GetRequiredService<EmailConfirmationCodeProvider<RegistrationTokenUser>>();

        // then
        passwordReset.Should().NotBeNull();
        emailConfirmation.Should().NotBeNull();
    }

    [Theory]
    [InlineData("PasswordReset", 0, 2, TotpHashMode.Sha1)]
    [InlineData("PasswordReset", -1, 2, TotpHashMode.Sha1)]
    [InlineData("PasswordReset", 60, -1, TotpHashMode.Sha1)]
    [InlineData("PasswordReset", 60, 4, TotpHashMode.Sha1)]
    [InlineData("PasswordReset", 60, 2, (TotpHashMode)99)]
    [InlineData("", 60, 2, TotpHashMode.Sha1)]
    [InlineData("   ", 60, 2, TotpHashMode.Sha1)]
    public void should_reject_invalid_password_reset_code_provider_options_on_validation(
        string name,
        int timestepSeconds,
        int variance,
        TotpHashMode hashMode
    )
    {
        // given
        IServiceCollection services = new ServiceCollection();
        services
            .AddIdentityCore<RegistrationTokenUser>()
            .AddPasswordResetCodeProvider<RegistrationTokenUser>(options =>
            {
                options.Name = name;
                options.Timestep = TimeSpan.FromSeconds(timestepSeconds);
                options.Variance = variance;
                options.HashMode = hashMode;
            });
        using var provider = services.BuildServiceProvider();

        // when
        var act = () => provider.GetRequiredService<IOptions<PasswordResetCodeProviderOptions>>().Value;

        // then
        act.Should().Throw<OptionsValidationException>();
    }

    [Theory]
    [InlineData("EmailConfirmation", 0, 2, TotpHashMode.Sha1)]
    [InlineData("EmailConfirmation", -1, 2, TotpHashMode.Sha1)]
    [InlineData("EmailConfirmation", 60, -1, TotpHashMode.Sha1)]
    [InlineData("EmailConfirmation", 60, 4, TotpHashMode.Sha1)]
    [InlineData("EmailConfirmation", 60, 2, (TotpHashMode)99)]
    [InlineData("", 60, 2, TotpHashMode.Sha1)]
    [InlineData("   ", 60, 2, TotpHashMode.Sha1)]
    public void should_reject_invalid_email_confirmation_code_provider_options_on_validation(
        string name,
        int timestepSeconds,
        int variance,
        TotpHashMode hashMode
    )
    {
        // given
        IServiceCollection services = new ServiceCollection();
        services
            .AddIdentityCore<RegistrationTokenUser>()
            .AddEmailConfirmationCodeProvider<RegistrationTokenUser>(options =>
            {
                options.Name = name;
                options.Timestep = TimeSpan.FromSeconds(timestepSeconds);
                options.Variance = variance;
                options.HashMode = hashMode;
            });
        using var provider = services.BuildServiceProvider();

        // when
        var act = () => provider.GetRequiredService<IOptions<EmailConfirmationCodeProviderOptions>>().Value;

        // then
        act.Should().Throw<OptionsValidationException>();
    }

    [Fact]
    public void should_validate_code_provider_options_when_registered_without_configure_action()
    {
        // given — configureOptions is null, then invalid values are configured separately
        IServiceCollection services = new ServiceCollection();
        services
            .AddIdentityCore<RegistrationTokenUser>()
            .AddPasswordResetCodeProvider<RegistrationTokenUser>(null)
            .AddEmailConfirmationCodeProvider<RegistrationTokenUser>(null);
        services.Configure<PasswordResetCodeProviderOptions>(options => options.Variance = 4);
        services.Configure<EmailConfirmationCodeProviderOptions>(options => options.Variance = 4);
        using var provider = services.BuildServiceProvider();

        // when
        var passwordAct = () => provider.GetRequiredService<IOptions<PasswordResetCodeProviderOptions>>().Value;
        var emailAct = () => provider.GetRequiredService<IOptions<EmailConfirmationCodeProviderOptions>>().Value;

        // then
        passwordAct.Should().Throw<OptionsValidationException>();
        emailAct.Should().Throw<OptionsValidationException>();
    }

    private sealed class RegistrationTokenUser;
}
