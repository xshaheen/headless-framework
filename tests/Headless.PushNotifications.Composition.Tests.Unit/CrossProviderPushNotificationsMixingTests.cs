// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers.Text;
using System.Security.Cryptography;
using Headless.PushNotifications;
using Headless.PushNotifications.Apns;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Cross-cutting test that a single <c>AddHeadlessPushNotifications</c> call can compose a default service with
/// named instances from different providers — each owning its own keyed backend and options — without DI
/// collisions. Firebase creates its app lazily on first send, so a named Firebase instance resolves offline
/// (no credentials or network) as long as its options validate. APNs and Web Push likewise open no connection
/// until the first send, so named instances with locally generated keys resolve offline too.
/// </summary>
public sealed class CrossProviderPushNotificationsMixingTests
{
    [Fact]
    public void should_register_default_and_heterogeneous_named_providers_without_collision()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var privateKey = key.ExportPkcs8PrivateKeyPem();
        var vapidParams = key.ExportParameters(includePrivateParameters: true);
        var vapidPublicKey = Base64Url.EncodeToString([0x04, .. vapidParams.Q.X!, .. vapidParams.Q.Y!]);
        var vapidPrivateKey = Base64Url.EncodeToString(vapidParams.D!);

        // when - a default Noop plus named Noop, Firebase, APNs, and WebPush instances, all in a single call.
        services.AddHeadlessPushNotifications(setup =>
        {
            setup.UseNoop();
            setup.AddNamed("audit", static instance => instance.UseNoop());
            setup.AddNamed("marketing", static instance => instance.UseFirebase(static o => o.Json = "{}"));
            setup.AddNamed("ios", instance =>
                instance.UseApns(o =>
                {
                    o.KeyId = "ABC123DEFG";
                    o.TeamId = "TEAM123456";
                    o.PrivateKey = privateKey;
                    o.BundleId = "com.example.app";
                })
            );
            setup.AddNamed("web", instance =>
                instance.UseWebPush(o =>
                {
                    o.Subject = "mailto:ops@example.com";
                    o.PublicKey = vapidPublicKey;
                    o.PrivateKey = vapidPrivateKey;
                })
            );
        });
        using var provider = services.BuildServiceProvider();

        // then - the default and every named service resolve to their own provider type. Service types are
        // internal to their packages, so assert by runtime type name.
        var serviceProvider = provider.GetRequiredService<IPushNotificationServiceProvider>();
        provider
            .GetRequiredService<IPushNotificationService>()
            .GetType()
            .Name.Should()
            .Be("NoopPushNotificationService");
        serviceProvider.GetService("audit").GetType().Name.Should().Be("NoopPushNotificationService");
        serviceProvider.GetService("marketing").GetType().Name.Should().Be("FcmPushNotificationService");
        serviceProvider.GetService("ios").GetType().Name.Should().Be("ApnsPushNotificationService");
        serviceProvider.GetService("web").GetType().Name.Should().Be("WebPushNotificationService");

        // keyed resolution stays in sync with the factory for every name.
        foreach (var name in (string[])["audit", "marketing", "ios", "web"])
        {
            provider
                .GetRequiredKeyedService<IPushNotificationService>(name)
                .Should()
                .BeSameAs(serviceProvider.GetService(name));
        }

        serviceProvider.RegisteredNames.Should().BeEquivalentTo(["audit", "marketing", "ios", "web"]);
    }

    [Fact]
    public void should_resolve_the_typed_apns_service_only_for_a_named_apns_instance()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var privateKey = key.ExportPkcs8PrivateKeyPem();

        services.AddHeadlessPushNotifications(setup =>
        {
            setup.UseNoop();
            setup.AddNamed("marketing", static instance => instance.UseFirebase(static o => o.Json = "{}"));
            setup.AddNamed("ios", instance =>
                instance.UseApns(o =>
                {
                    o.KeyId = "ABC123DEFG";
                    o.TeamId = "TEAM123456";
                    o.PrivateKey = privateKey;
                    o.BundleId = "com.example.app";
                })
            );
        });

        // when
        using var provider = services.BuildServiceProvider();

        // then - the typed APNs service is the same instance as the named shared service, and no other
        // provider exposes it.
        provider
            .GetRequiredKeyedService<IApnsPushNotificationService>("ios")
            .Should()
            .BeSameAs(provider.GetRequiredKeyedService<IPushNotificationService>("ios"));
        provider.GetKeyedService<IApnsPushNotificationService>("marketing").Should().BeNull();
        provider.GetService<IApnsPushNotificationService>().Should().BeNull();
    }
}
