// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;

namespace Headless.Messaging.AzureServiceBus.Helpers;

/// <summary>Utility helpers for Azure Service Bus connection and address resolution.</summary>
internal static class ServiceBusHelpers
{
    /// <summary>The <see cref="BrokerAddress.Name"/> every Azure Service Bus address carries.</summary>
    public const string BrokerName = "servicebus";

    /// <summary>
    /// Creates a <see cref="ServiceBusClient"/> from the configured authentication mode: token
    /// credential + namespace when <see cref="AzureServiceBusMessagingOptions.TokenCredential"/> is
    /// set, otherwise the SAS connection string.
    /// </summary>
    /// <param name="options">The messaging options carrying the authentication configuration.</param>
    public static ServiceBusClient CreateClient(AzureServiceBusMessagingOptions options)
    {
        var clientOptions = new ServiceBusClientOptions();
        options.ClientOptions?.Invoke(clientOptions);

        return options.TokenCredential is null
            ? new ServiceBusClient(options.ConnectionString, clientOptions)
            : new ServiceBusClient(options.Namespace, options.TokenCredential, clientOptions);
    }

    /// <summary>
    /// Creates a <see cref="ServiceBusAdministrationClient"/> from
    /// <see cref="AzureServiceBusMessagingOptions.AdministrationConnectionString"/> when it is set, otherwise from the
    /// authentication mode <see cref="CreateClient"/> uses.
    /// </summary>
    /// <param name="options">The messaging options carrying the authentication configuration.</param>
    /// <param name="clientOptions">The administration client's options, or <see langword="null"/> for the SDK defaults.</param>
    public static ServiceBusAdministrationClient CreateAdministrationClient(
        AzureServiceBusMessagingOptions options,
        ServiceBusAdministrationClientOptions? clientOptions = null
    )
    {
        clientOptions ??= new ServiceBusAdministrationClientOptions();

        if (!string.IsNullOrWhiteSpace(options.AdministrationConnectionString))
        {
            return new ServiceBusAdministrationClient(options.AdministrationConnectionString, clientOptions);
        }

        return options.TokenCredential is null
            ? new ServiceBusAdministrationClient(options.ConnectionString, clientOptions)
            : new ServiceBusAdministrationClient(options.Namespace, options.TokenCredential, clientOptions);
    }

    /// <summary>
    /// Resolves the broker address from either a Service Bus connection string or a namespace hostname.
    /// </summary>
    /// <param name="connectionString">A Service Bus SAS connection string, or <see langword="null"/>.</param>
    /// <param name="namespace">
    /// The fully-qualified Service Bus namespace hostname, or <see langword="null"/>.
    /// When both are supplied, <paramref name="namespace"/> takes precedence.
    /// </param>
    /// <returns>A <c>BrokerAddress</c> suitable for telemetry and health checks.</returns>
    /// <exception cref="ArgumentException">Both parameters are null or whitespace.</exception>
    /// <exception cref="InvalidOperationException">The namespace cannot be extracted from the connection string.</exception>
    public static BrokerAddress GetBrokerAddress(string? connectionString, string? @namespace) =>
        new(BrokerName, GetBrokerEndpoint(connectionString, @namespace));

    /// <summary>
    /// Resolves the endpoint of <see cref="GetBrokerAddress"/>, for a caller that caches it instead of parsing the
    /// connection string again.
    /// </summary>
    /// <param name="connectionString">A Service Bus SAS connection string, or <see langword="null"/>.</param>
    /// <param name="namespace">The fully-qualified Service Bus namespace hostname, or <see langword="null"/>.</param>
    /// <returns>The namespace, or the endpoint extracted from the connection string.</returns>
    /// <exception cref="ArgumentException">Both parameters are null or whitespace.</exception>
    /// <exception cref="InvalidOperationException">The namespace cannot be extracted from the connection string.</exception>
    public static string? GetBrokerEndpoint(string? connectionString, string? @namespace)
    {
        var host = (@namespace, connectionString) switch
        {
            _ when string.IsNullOrWhiteSpace(@namespace) && string.IsNullOrWhiteSpace(connectionString) =>
                throw new ArgumentException(
                    "Either connection string or namespace are required.",
                    nameof(connectionString)
                ),
            _ when string.IsNullOrWhiteSpace(connectionString)
                    || (!string.IsNullOrWhiteSpace(@namespace) && !string.IsNullOrWhiteSpace(connectionString)) =>
                @namespace,
            _ when string.IsNullOrWhiteSpace(@namespace) => _TryGetEndpointFromConnectionString(
                connectionString,
                out var extractedValue
            )
                ? extractedValue
                : throw new InvalidOperationException("Unable to extract namespace from connection string."),
            _ => throw new InvalidOperationException("Unhandled case in switch expression."),
        };

        return host;
    }

    private static bool _TryGetEndpointFromConnectionString(string? connectionString, out string? @namespace)
    {
        @namespace = string.Empty;

        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return false;
        }

        foreach (var segment in connectionString.Split(';'))
        {
            var separatorIndex = segment.IndexOf('=', StringComparison.Ordinal);

            if (separatorIndex <= 0)
            {
                continue;
            }

            var key = segment[..separatorIndex].Trim();

            if (!string.Equals(key, "Endpoint", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var value = segment[(separatorIndex + 1)..].Trim();

            if (string.IsNullOrEmpty(value))
            {
                return false;
            }

            if (!value.Contains("://", StringComparison.Ordinal))
            {
                value = "sb://" + value;
            }

            if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || string.IsNullOrWhiteSpace(uri.Host))
            {
                return false;
            }

            @namespace = uri.ToString();

            return true;
        }

        return false;
    }
}
