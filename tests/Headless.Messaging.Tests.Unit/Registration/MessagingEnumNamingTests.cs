// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json.Serialization;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Serializer;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Registration;

public sealed class MessagingEnumNamingTests : TestBase
{
    [Fact]
    public async Task should_keep_the_spelling_of_a_body_without_a_naming()
    {
        await using var provider = _Provider(named: false);

        (await _WriteAsync(provider)).Should().Be("""{"State":"inProgress"}""");
    }

    [Fact]
    public async Task should_write_a_body_by_the_naming_and_read_one_published_before_it()
    {
        await using var provider = _Provider(named: true);

        (await _WriteAsync(provider)).Should().Be("""{"State":"in_progress"}""");
        (await _ReadAsync(provider, """{"State":"in_progress"}"""))
            .Should()
            .Be(new NamedMessage(MessageState.InProgress));
        (await _ReadAsync(provider, """{"State":"inProgress"}"""))
            .Should()
            .Be(new NamedMessage(MessageState.InProgress));
    }

    [Fact]
    public async Task should_keep_the_enum_converter_the_application_chose()
    {
        await using var provider = _Provider(named: true, setup =>
        {
            var converters = setup.Options.JsonSerializerOptions.Converters;
            converters.Remove(converters.Single(x => x is JsonStringEnumConverter));
            converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.KebabCaseLower));
        });

        (await _WriteAsync(provider)).Should().Be("""{"State":"in-progress"}""");
    }

    [Fact]
    public async Task should_keep_the_policy_the_application_gave_the_preset()
    {
        await using var provider = _Provider(named: true, setup =>
            JsonConstants.ConfigureInternalJsonOptions(
                setup.Options.JsonSerializerOptions,
                JsonNamingPolicy.KebabCaseLower
            )
        );

        (await _WriteAsync(provider)).Should().Be("""{"state":"in-progress"}""");
    }

    private static ServiceProvider _Provider(bool named, Action<MessagingSetupBuilder>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessMessaging(setup => configure?.Invoke(setup));

        if (named)
        {
            services.AddHeadlessEnumNaming(JsonNamingPolicy.SnakeCaseLower, EnumStorageNaming.MemberName);
        }

        return services.BuildServiceProvider();
    }

    private static async Task<string> _WriteAsync(ServiceProvider provider)
    {
        var message = new Message(_Headers(), new NamedMessage(MessageState.InProgress));
        var transport = await provider
            .GetRequiredService<IMessageSerializer>()
            .SerializeToTransportMessageAsync(message, AbortToken);

        return Encoding.UTF8.GetString(transport.Body.Span);
    }

    private static async Task<object?> _ReadAsync(ServiceProvider provider, string body)
    {
        var message = await provider
            .GetRequiredService<IMessageSerializer>()
            .DeserializeAsync(
                new TransportMessage(_Headers(), Encoding.UTF8.GetBytes(body)),
                typeof(NamedMessage),
                AbortToken
            );

        return message.Value;
    }

    private static Dictionary<string, string?> _Headers() =>
        new(StringComparer.Ordinal)
        {
            [Headers.MessageId] = Guid.NewGuid().ToString(),
            [Headers.MessageName] = "tests.enum-naming",
        };

    private sealed record NamedMessage(MessageState State);

    private enum MessageState
    {
        Queued = 0,
        InProgress = 1,
    }
}
