// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Authentication;
using Headless.Authentication.InMemory;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class ParameterlessCapabilityRegistrationTests : TestBase
{
    private const string _Pepper = "parameterless-pepper-at-least-32-characters-long";

    public static TheoryData<
        string,
        Action<HeadlessAuthenticationSetupBuilder>,
        Action<HeadlessAuthenticationSetupBuilder>
    > Capabilities { get; } =
        new()
        {
            { "challenges", static auth => auth.AddChallenges(), static auth => auth.AddChallenges(static _ => { }) },
            { "sessions", static auth => auth.AddSessions(), static auth => auth.AddSessions(static _ => { }) },
            { "jwt", static auth => auth.AddJwtTokens(), static auth => auth.AddJwtTokens(static _ => { }) },
            { "flow policy", static auth => auth.AddFlowPolicy(), static auth => auth.AddFlowPolicy(static _ => { }) },
        };

    [Theory]
    [MemberData(nameof(Capabilities), DisableDiscoveryEnumeration = true)]
    public void should_register_the_same_services_as_an_empty_configurator(
        string capability,
        Action<HeadlessAuthenticationSetupBuilder> parameterless,
        Action<HeadlessAuthenticationSetupBuilder> emptyConfigurator
    )
    {
        var actual = _Describe(_Register(parameterless));

        actual.Should().Equal(_Describe(_Register(emptyConfigurator)), capability);
        actual.Should().NotEqual(_Describe(_Register(static _ => { })), capability);
    }

    [Fact]
    public async Task should_keep_the_default_options_and_those_configured_elsewhere()
    {
        await using var actual = _Build(static auth =>
            auth.AddChallenges().AddSessions().AddJwtTokens().AddFlowPolicy()
        );
        await using var expected = _Build(static auth =>
            auth.AddChallenges(static _ => { })
                .AddSessions(static _ => { })
                .AddJwtTokens(static _ => { })
                .AddFlowPolicy(static _ => { })
        );

        _Options<ChallengeOptions>(actual).Should().BeEquivalentTo(_Options<ChallengeOptions>(expected));
        _Options<SessionOptions>(actual).Should().BeEquivalentTo(_Options<SessionOptions>(expected));
        _Options<SignInFlowPolicyOptions>(actual).Should().BeEquivalentTo(_Options<SignInFlowPolicyOptions>(expected));
        _Options<JwtTokenOptions>(actual).Should().BeEquivalentTo(_Options<JwtTokenOptions>(expected));
        _Options<ChallengeOptions>(actual).Pepper.Should().Be(_Pepper);
    }

    [Fact]
    public async Task should_keep_an_earlier_configurator_when_called_again_without_one()
    {
        await using var provider = _Build(static auth =>
            auth.AddSessions(static s => s.GraceWindow = TimeSpan.FromSeconds(3)).AddSessions()
        );

        _Options<SessionOptions>(provider).GraceWindow.Should().Be(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task should_keep_the_default_jwt_realm_validated_beside_a_named_realm()
    {
        var services = _Register(static auth =>
            auth.AddJwtTokens()
                .AddJwtRealm("admin", static j =>
                {
                    j.Issuer = "https://admin.example.com";
                    j.Audiences = ["admin"];
                    j.AddSymmetricKey("admin-key", _Pepper);
                })
        );
        await using var provider = services.BuildServiceProvider();

        // Nothing configured the default realm's issuer, so its options fail instead of going unvalidated.
        provider.Invoking(static x => _Options<JwtTokenOptions>(x)).Should().Throw<OptionsValidationException>();
    }

    private static ServiceCollection _Register(Action<HeadlessAuthenticationSetupBuilder> configure)
    {
        var services = new ServiceCollection();
        services.AddHeadlessAuthentication(auth =>
        {
            auth.UseInMemory();
            configure(auth);
        });

        return services;
    }

    private static ServiceProvider _Build(Action<HeadlessAuthenticationSetupBuilder> configure)
    {
        var services = _Register(configure);
        services.Configure<ChallengeOptions>(static o => o.Pepper = _Pepper);
        services.Configure<SessionOptions>(static o => o.Pepper = _Pepper);
        services.Configure<JwtTokenOptions>(static o =>
        {
            o.Issuer = "https://auth.example.com";
            o.Audiences = ["api"];
            o.AddSymmetricKey("key", _Pepper);
        });

        return services.BuildServiceProvider();
    }

    private static List<string> _Describe(ServiceCollection services) =>
        [.. services.Select(static d => $"{d.ServiceType}|{d.ServiceKey}|{d.Lifetime}|{_Implementation(d)}")];

    private static Type? _Implementation(ServiceDescriptor descriptor) =>
        descriptor.IsKeyedService
            ? descriptor.KeyedImplementationType
            : descriptor.ImplementationType ?? descriptor.ImplementationInstance?.GetType();

    private static TOptions _Options<TOptions>(IServiceProvider provider)
        where TOptions : class => provider.GetRequiredService<IOptions<TOptions>>().Value;
}
