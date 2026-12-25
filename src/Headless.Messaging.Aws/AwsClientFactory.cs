// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Amazon.SimpleNotificationService;
using Amazon.SQS;

namespace Headless.Messaging.Aws;

/// <summary>
/// Factory methods for creating AWS SNS and SQS clients with consistent configuration.
/// </summary>
internal static class AwsClientFactory
{
    /// <summary>
    /// Creates an SNS client with appropriate configuration based on options.
    /// </summary>
    /// <param name="options">AWS SQS options containing credentials and service URLs.</param>
    /// <returns>Configured SNS client.</returns>
    public static IAmazonSimpleNotificationService CreateSnsClient(AmazonSqsMessagingOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.SnsServiceUrl))
        {
            return options.Credentials != null
                ? new AmazonSimpleNotificationServiceClient(options.Credentials, AwsRegion.GetEndpoint(options))
                : new AmazonSimpleNotificationServiceClient(AwsRegion.GetEndpoint(options));
        }

        var config = new AmazonSimpleNotificationServiceConfig
        {
            ServiceURL = options.SnsServiceUrl,
            AuthenticationRegion = AwsRegion.GetSigningRegion(options.SnsServiceUrl, options),
        };
        return options.Credentials != null
            ? new AmazonSimpleNotificationServiceClient(options.Credentials, config)
            : new AmazonSimpleNotificationServiceClient(config);
    }

    /// <summary>
    /// Creates an SQS client with appropriate configuration based on options.
    /// </summary>
    /// <param name="options">AWS SQS options containing credentials and service URLs.</param>
    /// <returns>Configured SQS client.</returns>
    public static IAmazonSQS CreateSqsClient(AmazonSqsMessagingOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.SqsServiceUrl))
        {
            return options.Credentials != null
                ? new AmazonSQSClient(options.Credentials, AwsRegion.GetEndpoint(options))
                : new AmazonSQSClient(AwsRegion.GetEndpoint(options));
        }

        var config = new AmazonSQSConfig
        {
            ServiceURL = options.SqsServiceUrl,
            AuthenticationRegion = AwsRegion.GetSigningRegion(options.SqsServiceUrl, options),
        };
        return options.Credentials != null
            ? new AmazonSQSClient(options.Credentials, config)
            : new AmazonSQSClient(config);
    }
}
