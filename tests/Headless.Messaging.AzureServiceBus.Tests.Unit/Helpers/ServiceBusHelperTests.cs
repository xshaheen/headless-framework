// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;
using Headless.Messaging.AzureServiceBus;
using Headless.Messaging.AzureServiceBus.Helpers;
using Headless.Testing.Tests;

namespace Tests.Helpers;

public sealed class ServiceBusHelpersTests : TestBase
{
    [Fact]
    public async Task should_create_client_from_connection_string_when_no_token_credentialAsync()
    {
        // given
        var options = new AzureServiceBusMessagingOptions
        {
            ConnectionString =
                "Endpoint=sb://mynamespace.servicebus.windows.net/;SharedAccessKeyName=myPolicy;SharedAccessKey=myKey",
        };

        // when
        await using var client = ServiceBusHelpers.CreateClient(options);

        // then
        client.FullyQualifiedNamespace.Should().Be("mynamespace.servicebus.windows.net");
    }

    [Fact]
    public async Task should_apply_the_configured_client_options()
    {
        // given
        var options = new AzureServiceBusMessagingOptions
        {
            ConnectionString =
                "Endpoint=sb://mynamespace.servicebus.windows.net/;SharedAccessKeyName=myPolicy;SharedAccessKey=myKey",
            ClientOptions = clientOptions =>
            {
                clientOptions.TransportType = ServiceBusTransportType.AmqpWebSockets;
                clientOptions.Identifier = "orders-api";
            },
        };

        // when
        await using var client = ServiceBusHelpers.CreateClient(options);

        // then
        client.TransportType.Should().Be(ServiceBusTransportType.AmqpWebSockets);
        client.Identifier.Should().Be("orders-api");
    }

    [Fact]
    public async Task should_apply_the_configured_client_options_with_a_token_credential()
    {
        // given
        var options = new AzureServiceBusMessagingOptions
        {
            Namespace = "othernamespace.servicebus.windows.net",
            TokenCredential = Substitute.For<TokenCredential>(),
            ClientOptions = clientOptions => clientOptions.TransportType = ServiceBusTransportType.AmqpWebSockets,
        };

        // when
        await using var client = ServiceBusHelpers.CreateClient(options);

        // then
        client.TransportType.Should().Be(ServiceBusTransportType.AmqpWebSockets);
    }

    [Fact]
    public async Task should_create_client_from_namespace_when_token_credential_setAsync()
    {
        // given
        var options = new AzureServiceBusMessagingOptions
        {
            Namespace = "othernamespace.servicebus.windows.net",
            TokenCredential = Substitute.For<TokenCredential>(),
        };

        // when
        await using var client = ServiceBusHelpers.CreateClient(options);

        // then
        client.FullyQualifiedNamespace.Should().Be("othernamespace.servicebus.windows.net");
    }

    [Fact]
    public void should_create_administration_client_from_connection_string_when_no_token_credential()
    {
        // given
        var options = new AzureServiceBusMessagingOptions
        {
            ConnectionString =
                "Endpoint=sb://mynamespace.servicebus.windows.net/;SharedAccessKeyName=myPolicy;SharedAccessKey=myKey",
        };

        // when
        var client = ServiceBusHelpers.CreateAdministrationClient(options);

        // then
        client.Should().NotBeNull();
    }

    [Fact]
    public void should_create_administration_client_from_namespace_when_token_credential_set()
    {
        // given
        var options = new AzureServiceBusMessagingOptions
        {
            Namespace = "othernamespace.servicebus.windows.net",
            TokenCredential = Substitute.For<TokenCredential>(),
        };

        // when
        var client = ServiceBusHelpers.CreateAdministrationClient(options);

        // then
        client.Should().NotBeNull();
    }

    [Fact]
    public async Task should_send_administration_calls_to_the_connection_string_when_no_administration_connection_string()
    {
        // given
        var options = new AzureServiceBusMessagingOptions
        {
            ConnectionString =
                "Endpoint=sb://mynamespace.servicebus.windows.net/;SharedAccessKeyName=myPolicy;SharedAccessKey=myKey",
        };

        // when
        var request = await _CaptureAdministrationRequestAsync(options);

        // then
        request.Host.Should().Be("mynamespace.servicebus.windows.net");
    }

    [Fact]
    public async Task should_send_administration_calls_to_the_administration_connection_string_when_set()
    {
        // given
        var options = new AzureServiceBusMessagingOptions
        {
            ConnectionString =
                "Endpoint=sb://localhost;SharedAccessKeyName=k;SharedAccessKey=v;UseDevelopmentEmulator=true;",
            AdministrationConnectionString =
                "Endpoint=sb://admin.example.test:5300;SharedAccessKeyName=k;SharedAccessKey=v;UseDevelopmentEmulator=true;",
        };

        // when
        var request = await _CaptureAdministrationRequestAsync(options);

        // then
        request.Host.Should().Be("admin.example.test");
        request.Port.Should().Be(5300);
    }

    [Fact]
    public async Task should_prefer_the_administration_connection_string_over_the_token_credential()
    {
        // given
        var credential = Substitute.For<TokenCredential>();
        var options = new AzureServiceBusMessagingOptions
        {
            Namespace = "othernamespace.servicebus.windows.net",
            TokenCredential = credential,
            AdministrationConnectionString =
                "Endpoint=sb://admin.example.test:5300;SharedAccessKeyName=k;SharedAccessKey=v;UseDevelopmentEmulator=true;",
        };

        // when
        var request = await _CaptureAdministrationRequestAsync(options);

        // then
        request.Host.Should().Be("admin.example.test");
        credential.ReceivedCalls().Should().BeEmpty();
    }

    // Sends one administration call through a transport that records where it went and stops it there, so the test
    // reads the endpoint the client really uses without any network.
    private static async Task<Uri> _CaptureAdministrationRequestAsync(AzureServiceBusMessagingOptions options)
    {
        using var handler = new CapturingHandler();
        using var httpClient = new HttpClient(handler);
        var clientOptions = new ServiceBusAdministrationClientOptions
        {
            Transport = new HttpClientTransport(httpClient),
        };
        clientOptions.Retry.MaxRetries = 0;
        var client = ServiceBusHelpers.CreateAdministrationClient(options, clientOptions);

        await FluentActions
            .Awaiting(() => client.GetNamespacePropertiesAsync(AbortToken))
            .Should()
            .ThrowAsync<CapturedRequestException>();

        handler.RequestUri.Should().NotBeNull();

        return handler.RequestUri!;
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public Uri? RequestUri { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            RequestUri = request.RequestUri;

            throw new CapturedRequestException();
        }
    }

    private sealed class CapturedRequestException : Exception;

    [Fact]
    public void should_throw_argument_exception_when_get_broker_address_both_inputs_are_null()
    {
        // given
        const string? connectionString = null;
        const string? @namespace = null;

        // when & then
        Action testCode = () => ServiceBusHelpers.GetBrokerAddress(connectionString, @namespace);

        testCode
            .Should()
            .ThrowExactly<ArgumentException>()
            .WithMessage("Either connection string or namespace are required.*");
    }

    [Fact]
    public void should_return_namespace_when_get_broker_address_connection_string_is_null()
    {
        // given
        const string? connectionString = null;
        const string? @namespace = "sb://mynamespace.servicebus.windows.net/";

        // when
        var result = ServiceBusHelpers.GetBrokerAddress(connectionString, @namespace);

        // then
        result.Name.Should().Be("servicebus");
        result.Endpoint.Should().Be("sb://mynamespace.servicebus.windows.net/");
    }

    [Fact]
    public void should_return_extracted_namespace_when_get_broker_address_namespace_is_null()
    {
        // given
        const string? connectionString =
            "Endpoint=sb://mynamespace.servicebus.windows.net/;SharedAccessKeyName=myPolicy;SharedAccessKey=myKey";
        const string? @namespace = null;

        // when
        var result = ServiceBusHelpers.GetBrokerAddress(connectionString, @namespace);

        // then
        result.Name.Should().Be("servicebus");
        result.Endpoint.Should().Be("sb://mynamespace.servicebus.windows.net/");
    }

    [Fact]
    public void should_throw_invalid_operation_exception_when_get_broker_address_namespace_extraction_fails()
    {
        // given
        const string? connectionString = "InvalidConnectionString";
        const string? @namespace = null;

        // when & then
        var func = () => ServiceBusHelpers.GetBrokerAddress(connectionString, @namespace);

        func.Should()
            .ThrowExactly<InvalidOperationException>()
            .WithMessage("Unable to extract namespace from connection string.");
    }

    [Fact]
    public void should_return_namespace_when_get_broker_address_both_namespace_and_connection_string_are_provided()
    {
        // given
        const string? connectionString =
            "Endpoint=sb://mynamespace.servicebus.windows.net/;SharedAccessKeyName=myPolicy;SharedAccessKey=myKey";
        const string? @namespace = "anothernamespace";

        // when
        var result = ServiceBusHelpers.GetBrokerAddress(connectionString, @namespace);

        // then
        result.Name.Should().Be("servicebus");
        result.Endpoint.Should().Be("anothernamespace");
    }

    [Fact]
    public void should_return_extracted_namespace_when_get_broker_address_connection_string_is_valid_and_namespace_is_empty()
    {
        // given
        const string? connectionString =
            "Endpoint=sb://mynamespace.servicebus.windows.net/;SharedAccessKeyName=myPolicy;SharedAccessKey=myKey";
        const string? @namespace = "";

        // when
        var result = ServiceBusHelpers.GetBrokerAddress(connectionString, @namespace);

        // then
        result.Name.Should().Be("servicebus");
        result.Endpoint.Should().Be("sb://mynamespace.servicebus.windows.net/");
    }

    [Fact]
    public void should_return_namespace_when_get_broker_address_connection_string_is_empty()
    {
        // given
        const string? connectionString = "";
        const string? @namespace = "sb://mynamespace.servicebus.windows.net/";

        // when
        var result = ServiceBusHelpers.GetBrokerAddress(connectionString, @namespace);

        // then
        result.Name.Should().Be("servicebus");
        result.Endpoint.Should().Be("sb://mynamespace.servicebus.windows.net/");
    }

    [Theory]
    [InlineData(
        "SharedAccessKeyName=myPolicy; SharedAccessKey=myKey; Endpoint=sb://mynamespace.servicebus.windows.net/",
        "sb://mynamespace.servicebus.windows.net/"
    )]
    [InlineData(
        "Endpoint=mynamespace.servicebus.windows.net;SharedAccessKeyName=myPolicy;SharedAccessKey=myKey",
        "sb://mynamespace.servicebus.windows.net/"
    )]
    public void should_extract_endpoint_from_connection_string_with_whitespace_or_without_scheme(
        string connectionString,
        string expectedEndpoint
    )
    {
        var result = ServiceBusHelpers.GetBrokerAddress(connectionString, @namespace: null);

        result.Name.Should().Be("servicebus");
        result.Endpoint.Should().Be(expectedEndpoint);
    }

    [Fact]
    public void should_throw_invalid_operation_exception_when_endpoint_uri_is_malformed()
    {
        const string connectionString =
            "Endpoint=://not a valid uri;SharedAccessKeyName=myPolicy;SharedAccessKey=myKey";

        var act = () => ServiceBusHelpers.GetBrokerAddress(connectionString, @namespace: null);

        act.Should()
            .ThrowExactly<InvalidOperationException>()
            .WithMessage("Unable to extract namespace from connection string.");
    }
}
