// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Messaging.Aws;

/// <summary>
/// Looks up the region when <see cref="AmazonSqsMessagingOptions.Region"/> is unset. A service, so a test can replace
/// the SDK lookup, whose answer depends on the machine it runs on.
/// </summary>
/// <returns>The region system name, or <see langword="null"/> when no region is configured anywhere.</returns>
internal delegate string? AwsFallbackRegionResolver();
