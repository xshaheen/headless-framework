// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Emails;
using Headless.Messaging;
using Headless.MultiTenancy;
using Headless.Notifications;
using Headless.Notifications.Testing;
using Headless.PushNotifications;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>What the application decides at send time: the policy recheck, the address, and the tenant it runs in.</summary>
public sealed class NotificationSendTimeResolutionTests : TestBase
{
    private const string _Address = "ada@example.com";

    private readonly INotificationChannelSender _sender = _CreateSender();
    private readonly List<NotificationRenderContext> _rendered = [];

    [Fact]
    public void should_queue_only_the_send_id_and_tenant()
    {
        var message = new NotificationDispatchMessage { SendId = Guid.CreateVersion7(), TenantId = "acme" };

        using var json = JsonSerializer.SerializeToDocument(message);

        json.RootElement.EnumerateObject().Select(x => x.Name).Should().BeEquivalentTo("SendId", "TenantId");
    }

    [Fact]
    public async Task should_resolve_the_address_at_send_time_in_the_tenant_of_the_ledger_row()
    {
        NotificationRecipientContext? resolved = null;
        string? resolverTenant = null;
        string? rendererTenant = null;
        ServiceProvider? root = null;
        await using var provider = _BuildProvider(
            setup =>
                setup.Services.AddSingleton<INotificationRecipientResolver>(
                    new DelegateNotificationRecipientResolver(
                        (context, _) =>
                        {
                            resolved = context;
                            resolverTenant = root!.GetRequiredService<ICurrentTenant>().Id;

                            return ValueTask.FromResult<NotificationDestination?>(
                                new NotificationDestination { Email = _Address }
                            );
                        }
                    )
                ),
            onRender: () => rendererTenant = root!.GetRequiredService<ICurrentTenant>().Id
        );
        root = provider;
        var sendId = await _InsertAsync(provider, tenantId: "acme", senderName: "transactional");

        // The queued message says nothing about the tenant, and the ambient tenant is another one.
        using (provider.GetRequiredService<ICurrentTenant>().Change("globex"))
        {
            await _ExecuteAsync(provider, sendId);
            provider.GetRequiredService<ICurrentTenant>().Id.Should().Be("globex");
        }

        resolved
            .Should()
            .Be(
                new NotificationRecipientContext
                {
                    SendId = sendId,
                    TenantId = "acme",
                    EventId = $"evt-{sendId:N}",
                    NotificationType = "orders.shipped",
                    Channel = NotificationChannels.Email,
                    RecipientKind = "user",
                    RecipientId = "u-1",
                }
            );
        resolverTenant.Should().Be("acme");
        rendererTenant.Should().Be("acme");

        var context = _rendered.Should().ContainSingle().Subject;
        context.Destination!.Email.Should().Be(_Address);
        context.SenderName.Should().Be("transactional");
        (await _GetRecordAsync(provider, sendId)).SendStatus.Should().Be(NotificationSendStatus.Sent);
    }

    [Theory]
    [InlineData(false, "recipient_not_found")]
    [InlineData(true, "missing_destination")]
    public async Task should_deny_a_send_without_a_recipient_or_an_address(bool recipientExists, string reason)
    {
        await using var provider = _BuildProvider(
            setup =>
                setup.Services.AddSingleton<INotificationRecipientResolver>(
                    new DelegateNotificationRecipientResolver(
                        (_, _) =>
                            ValueTask.FromResult(
                                recipientExists ? new NotificationDestination { DisplayName = "Ada" } : null
                            )
                    )
                ),
            useBuiltInSender: true
        );
        var sendId = await _InsertAsync(provider);

        await _ExecuteAsync(provider, sendId);

        var record = await _GetRecordAsync(provider, sendId);
        record.SendStatus.Should().Be(NotificationSendStatus.Denied);
        record.DenialReason.Should().Be(reason);
        _rendered.Should().BeEmpty();
    }

    // A custom sender may target by recipient id or read an address of its own, so only it knows what is missing.
    [Fact]
    public async Task should_leave_the_destination_check_to_a_custom_sender()
    {
        await using var provider = _BuildProvider(_ResolveEmptyDestination);
        var sendId = await _InsertAsync(provider);

        await _ExecuteAsync(provider, sendId);

        (await _GetRecordAsync(provider, sendId)).SendStatus.Should().Be(NotificationSendStatus.Sent);
    }

    [Theory]
    [InlineData("device-1", NotificationSendStatus.Sent, null)]
    [InlineData(null, NotificationSendStatus.Denied, "missing_destination")]
    public async Task should_deny_a_push_only_when_the_renderer_supplies_no_client_identifier_either(
        string? clientIdentifier,
        NotificationSendStatus status,
        string? reason
    )
    {
        await using var provider = _BuildProvider(
            setup =>
            {
                _ResolveEmptyDestination(setup);
                setup.Services.AddHeadlessPushNotifications(push => push.UseDevelopment());
                setup.Services.AddSingleton<INotificationRenderer>(
                    new DelegateNotificationRenderer(
                        (_, _) =>
                            ValueTask.FromResult(
                                RenderedNotification.ForPush(
                                    new PushNotificationRequest { Title = "Title", Body = "Body" },
                                    clientIdentifier
                                )
                            )
                    )
                );
            },
            useBuiltInSender: true
        );
        var sendId = await _InsertAsync(provider, channel: NotificationChannels.Push);

        await _ExecuteAsync(provider, sendId);

        var record = await _GetRecordAsync(provider, sendId);
        record.SendStatus.Should().Be(status);
        record.DenialReason.Should().Be(reason);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public async Task should_use_the_default_sender_when_the_policy_names_a_blank_one(string senderName)
    {
        var policy = new RecordingPolicy(_ => [NotificationChannelDecision.Allow("email", senderName)]);
        await using var provider = _BuildProvider(setup =>
            setup.Services.AddSingleton<INotificationChannelPolicy>(policy)
        );
        var request = new NotificationRequest
        {
            EventId = "evt-blank-sender",
            NotificationType = "orders.shipped",
            TemplateCode = "order_shipped",
            Recipients = [new NotificationRecipient { Kind = "user", Id = "u-1" }],
        };

        var result = await provider.GetRequiredService<INotificationDispatcher>().DispatchAsync(request, AbortToken);

        var record = await _GetRecordAsync(provider, result.Entries.Single().SendId!.Value);
        record.SendStatus.Should().Be(NotificationSendStatus.Pending);
        record.SenderName.Should().BeNull();
    }

    [Fact]
    public async Task should_let_the_renderer_supply_the_address_without_a_resolver()
    {
        await using var provider = _BuildProvider(_ => { });
        var sendId = await _InsertAsync(provider);

        await _ExecuteAsync(provider, sendId);

        _rendered.Should().ContainSingle().Which.Destination.Should().BeNull();
        (await _GetRecordAsync(provider, sendId)).SendStatus.Should().Be(NotificationSendStatus.Sent);
    }

    [Theory]
    [InlineData("deny", "event_withdrawn")]
    [InlineData("omit", "channel_not_selected")]
    public async Task should_stop_a_send_the_policy_no_longer_allows(string answer, string reason)
    {
        var policy = new RecordingPolicy(context =>
            string.Equals(answer, "deny", StringComparison.Ordinal)
                ? [NotificationChannelDecision.Deny(context.CandidateChannels[0], reason)]
                : []
        );
        await using var provider = _BuildProvider(setup =>
        {
            setup.ConfigureOptions(o => o.RecheckPolicyBeforeSend = true);
            setup.Services.AddSingleton<INotificationChannelPolicy>(policy);
        });
        var sendId = await _InsertAsync(provider, tenantId: "acme", isCritical: true);

        await _ExecuteAsync(provider, sendId);

        var context = policy.Contexts.Should().ContainSingle().Subject;
        context.SendId.Should().Be(sendId);
        context.TenantId.Should().Be("acme");
        context.CandidateChannels.Should().Equal(NotificationChannels.Email);
        context.IsCritical.Should().BeTrue();
        context.UnitOfWork.Should().BeNull();

        var record = await _GetRecordAsync(provider, sendId);
        record.SendStatus.Should().Be(NotificationSendStatus.Denied);
        record.DenialReason.Should().Be(reason);
        await _ShouldNotHaveSentAsync();
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task should_recheck_the_policy_only_when_asked_and_keep_the_recorded_sender(
        bool recheck,
        int evaluations
    )
    {
        var policy = new RecordingPolicy(context =>
            [NotificationChannelDecision.Allow(context.CandidateChannels[0], senderName: "another")]
        );
        await using var provider = _BuildProvider(setup =>
        {
            setup.ConfigureOptions(o => o.RecheckPolicyBeforeSend = recheck);
            setup.Services.AddSingleton<INotificationChannelPolicy>(policy);
        });
        var sendId = await _InsertAsync(provider, senderName: "transactional");

        await _ExecuteAsync(provider, sendId);

        policy.Contexts.Should().HaveCount(evaluations);
        _rendered.Should().ContainSingle().Which.SenderName.Should().Be("transactional");
        (await _GetRecordAsync(provider, sendId)).SendStatus.Should().Be(NotificationSendStatus.Sent);
    }

    [Fact]
    public async Task should_evaluate_the_policy_in_the_tenant_the_request_names()
    {
        ServiceProvider? root = null;
        string? policyTenant = null;
        var policy = new RecordingPolicy(_ =>
        {
            policyTenant = root!.GetRequiredService<ICurrentTenant>().Id;

            return [NotificationChannelDecision.Deny("email", "not_now")];
        });
        await using var provider = _BuildProvider(setup =>
            setup.Services.AddSingleton<INotificationChannelPolicy>(policy)
        );
        root = provider;
        var currentTenant = provider.GetRequiredService<ICurrentTenant>();

        using (currentTenant.Change("globex"))
        {
            await provider
                .GetRequiredService<INotificationDispatcher>()
                .DispatchAsync(
                    new NotificationRequest
                    {
                        EventId = "evt-tenant",
                        NotificationType = "orders.shipped",
                        TemplateCode = "order_shipped",
                        TenantId = "acme",
                        Recipients = [new NotificationRecipient { Kind = "user", Id = "u-1" }],
                    },
                    AbortToken
                );
            currentTenant.Id.Should().Be("globex");
        }

        policyTenant.Should().Be("acme");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_show_the_policy_the_unit_the_dispatch_joined(bool enlisted)
    {
        var policy = new RecordingPolicy(static _ => [NotificationChannelDecision.Deny("email", "not_now")]);
        await using var provider = _BuildProvider(setup =>
            setup.Services.AddSingleton<INotificationChannelPolicy>(policy)
        );
        var request = new NotificationRequest
        {
            EventId = "evt-unit",
            NotificationType = "orders.shipped",
            TemplateCode = "order_shipped",
            Recipients = [new NotificationRecipient { Kind = "user", Id = "u-1" }],
        };

        await provider
            .GetRequiredService<IUnitOfWorkFactory>()
            .RunAsync(
                async (unit, _) =>
                {
                    if (enlisted)
                    {
                        await unit.Notifications.DispatchAsync(request, AbortToken);
                    }
                    else
                    {
                        await provider.GetRequiredService<INotificationDispatcher>().DispatchAsync(request, AbortToken);
                    }

                    var context = policy.Contexts.Should().ContainSingle().Subject;
                    context.UnitOfWork.Should().BeSameAs(enlisted ? unit : null);
                    context.SendId.Should().BeNull();
                    context.CandidateChannels.Should().BeEmpty();

                    await unit.RollbackAsync();
                },
                AbortToken
            );
    }

    [Fact]
    public async Task should_record_the_sender_name_and_criticality_and_refuse_a_name_that_does_not_fit()
    {
        var senderName = "transactional";
        var policy = new RecordingPolicy(_ => [NotificationChannelDecision.Allow("email", senderName)]);
        await using var provider = _BuildProvider(setup =>
            setup.Services.AddSingleton<INotificationChannelPolicy>(policy)
        );
        var dispatcher = provider.GetRequiredService<INotificationDispatcher>();
        var request = new NotificationRequest
        {
            EventId = "evt-sender",
            NotificationType = "orders.shipped",
            TemplateCode = "order_shipped",
            IsCritical = true,
            Recipients = [new NotificationRecipient { Kind = "user", Id = "u-1" }],
        };

        var result = await dispatcher.DispatchAsync(request, AbortToken);

        var record = await _GetRecordAsync(provider, result.Entries.Single().SendId!.Value);
        record.SenderName.Should().Be("transactional");
        record.IsCritical.Should().BeTrue();

        senderName = new string('s', 129);
        var tooLong = async () => await dispatcher.DispatchAsync(request with { EventId = "evt-long" }, AbortToken);
        await tooLong.Should().ThrowAsync<ArgumentException>();
    }

    private static void _ResolveEmptyDestination(HeadlessNotificationsSetupBuilder setup) =>
        setup.Services.AddSingleton<INotificationRecipientResolver>(
            new DelegateNotificationRecipientResolver(
                (_, _) => ValueTask.FromResult<NotificationDestination?>(new NotificationDestination())
            )
        );

    private ServiceProvider _BuildProvider(
        Action<HeadlessNotificationsSetupBuilder> configure,
        Action? onRender = null,
        bool useBuiltInSender = false
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddUnitOfWork();
        services.AddSingleton(Substitute.For<ICommittedQueue>());
        services.AddHeadlessNotifications(setup =>
        {
            setup.UseInMemory().UseMessagingDelivery();

            if (!useBuiltInSender)
            {
                setup.Services.AddSingleton(_sender);
            }

            setup.Services.AddSingleton<INotificationRenderer>(
                new DelegateNotificationRenderer(
                    (context, _) =>
                    {
                        onRender?.Invoke();
                        _rendered.Add(context);

                        return ValueTask.FromResult(
                            RenderedNotification.ForEmail(
                                new SendSingleEmailRequest
                                {
                                    From = "noreply@example.com",
                                    Destination = new EmailRequestDestination
                                    {
                                        ToAddresses = [new EmailRequestAddress(_Address)],
                                    },
                                    Subject = "Subject",
                                    MessageText = "Body",
                                }
                            )
                        );
                    }
                )
            );
            configure(setup);
        });

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    private async Task<Guid> _InsertAsync(
        ServiceProvider provider,
        string tenantId = "",
        string? senderName = null,
        bool isCritical = false,
        string channel = NotificationChannels.Email
    )
    {
        var sendId = Guid.CreateVersion7();
        await provider
            .GetRequiredService<INotificationLedgerStore>()
            .TryInsertAsync(
                new NotificationLedgerInsertRequest
                {
                    Id = sendId,
                    Key = new NotificationLedgerKey
                    {
                        TenantId = tenantId,
                        EventId = $"evt-{sendId:N}",
                        Channel = channel,
                        RecipientKind = "user",
                        RecipientId = "u-1",
                    },
                    NotificationType = "orders.shipped",
                    TemplateCode = "order_shipped",
                    SenderName = senderName,
                    IsCritical = isCritical,
                    SendStatus = NotificationSendStatus.Pending,
                },
                null,
                AbortToken
            );

        return sendId;
    }

    private ValueTask _ExecuteAsync(ServiceProvider provider, Guid sendId) =>
        provider
            .GetRequiredService<NotificationSendExecutor>()
            .ExecuteAsync(new NotificationDispatchMessage { SendId = sendId }, AbortToken);

    private async Task<NotificationSendRecord> _GetRecordAsync(ServiceProvider provider, Guid sendId) =>
        (await provider.GetRequiredService<INotificationLedgerInspector>().GetByIdAsync(sendId, AbortToken))!;

    private async Task _ShouldNotHaveSentAsync() =>
        await _sender
            .DidNotReceiveWithAnyArgs()
            .SendAsync(
                Arg.Any<NotificationRenderContext>(),
                Arg.Any<RenderedNotification>(),
                Arg.Any<CancellationToken>()
            );

    private static INotificationChannelSender _CreateSender()
    {
        var sender = Substitute.For<INotificationChannelSender>();
        sender.Channel.Returns(NotificationChannels.Email);
        sender
            .SendAsync(
                Arg.Any<NotificationRenderContext>(),
                Arg.Any<RenderedNotification>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(_ => ValueTask.FromResult(NotificationChannelSendResult.Sent("em-1")));

        return sender;
    }

    private sealed class RecordingPolicy(
        Func<NotificationChannelPolicyContext, IReadOnlyList<NotificationChannelDecision>> decide
    ) : INotificationChannelPolicy
    {
        public List<NotificationChannelPolicyContext> Contexts { get; } = [];

        public ValueTask<IReadOnlyList<NotificationChannelDecision>> EvaluateAsync(
            NotificationChannelPolicyContext context,
            CancellationToken cancellationToken
        )
        {
            Contexts.Add(context);

            return ValueTask.FromResult(decide(context));
        }
    }
}
