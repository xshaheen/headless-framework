// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.RegularExpressions;
using Amazon;

namespace Headless.Emails.Aws.Internal;

/// <summary>Decides which URLs lead to the Amazon SNS endpoint of a topic's region.</summary>
internal static partial class SnsHost
{
    /// <summary>Gets the SNS host of a configured topic, such as <c>sns.us-east-1.amazonaws.com</c>.</summary>
    public static string FromTopicArn(string topicArn)
    {
        var region = Arn.Parse(topicArn).Region;

        return $"sns.{region}.{RegionEndpoint.GetBySystemName(region).PartitionDnsSuffix}";
    }

    /// <summary>Checks that a URL is a certificate file on <paramref name="host"/>.</summary>
    /// <remarks>
    /// Only a plain <c>.pem</c> path is accepted. An SNS API call is a query on the same host, and its response can
    /// echo text the caller chose, a certificate included.
    /// </remarks>
    public static bool IsCertificateUrl(string? url, string host, [NotNullWhen(true)] out Uri? uri)
    {
        return _TryParse(url, host, out uri)
            && uri.Query.Length == 0
            && _CertificatePathRegex.IsMatch(uri.AbsolutePath);
    }

    /// <summary>Checks that a URL leads to <paramref name="host"/>.</summary>
    public static bool IsSubscribeUrl(string? url, string host, [NotNullWhen(true)] out Uri? uri)
    {
        return _TryParse(url, host, out uri);
    }

    private static bool _TryParse(string? url, string host, [NotNullWhen(true)] out Uri? uri)
    {
        return Uri.TryCreate(url, UriKind.Absolute, out uri)
            && string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal)
            && string.Equals(uri.IdnHost, host, StringComparison.OrdinalIgnoreCase)
            && uri.IsDefaultPort
            && uri.UserInfo.Length == 0
            && uri.Fragment.Length == 0;
    }

    [GeneratedRegex(
        @"\A/[A-Za-z0-9_-]+\.pem\z",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: RegexPatterns.MatchTimeoutMilliseconds
    )]
    private static partial Regex _CertificatePathRegex { get; }
}
