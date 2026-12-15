// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using OpenTelemetry;

namespace Headless.Cloudflare;

/// <summary>
/// Copies the Cloudflare Ray ID and data-center tags from a span's in-process parent, so database and outgoing HTTP
/// spans of a request carry them as the request span does.
/// </summary>
internal sealed class CloudflareActivityProcessor : BaseProcessor<Activity>
{
    public override void OnStart(Activity data)
    {
        if (data.Parent is not { } parent)
        {
            return;
        }

        _Copy(parent, data, CloudflareTelemetry.RayIdTag);
        _Copy(parent, data, CloudflareTelemetry.ColoTag);
    }

    private static void _Copy(Activity parent, Activity child, string tag)
    {
        if (parent.GetTagItem(tag) is string { Length: > 0 } value && child.GetTagItem(tag) is null)
        {
            child.SetTag(tag, value);
        }
    }
}
