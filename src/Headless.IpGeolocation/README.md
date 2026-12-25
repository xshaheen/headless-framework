# Headless.IpGeolocation

The provider-agnostic contract for resolving an IP address to a location, and the registration entry point for its providers.

## Why use this package

Services that inject `IIpGeolocator` depend on no geolocation database or vendor. The returned `IpLocation` carries country, subdivision, city, coordinates, time zone, and the autonomous system that owns the address. `AddHeadlessIpGeolocation` registers `IIpGeolocator` through exactly one provider and refuses a missing or duplicate provider at startup instead of at the first lookup.

## Install

```bash
dotnet add package Headless.IpGeolocation
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [IP geolocation guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/ip-geolocation.md#headlessipgeolocation)
