# Headless.Dashboard.Coordination

Coordination membership node discovery integration for the Headless dashboard.

## Problem Solved

Enables multi-node dashboard forwarding to discover peer nodes through Headless Coordination membership without requiring Consul or Kubernetes. Each node publishes its dashboard address in its Coordination membership descriptor during normal registration, and the dashboard discovers live peers from membership snapshots.

## Installation

```bash
dotnet add package Headless.Dashboard.Coordination
```

## Quick Start

```csharp
builder.Services.AddHeadlessDashboard(dashboard =>
{
    dashboard.ConfigureForwarding(forwarding =>
    {
        forwarding.SharedSecret = builder.Configuration["Dashboard:Forwarding:SharedSecret"]!;
    });

    dashboard.UseCoordinationDiscovery(options =>
    {
        options.AdvertisedAddress = "https://node-a.internal:5001";
    });
});
```

## Dependencies

- `Headless.Dashboard`
- `Headless.Coordination.Abstractions`
