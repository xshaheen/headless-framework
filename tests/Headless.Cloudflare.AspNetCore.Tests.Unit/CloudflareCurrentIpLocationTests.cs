// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Headless.Cloudflare;
using Headless.IpGeolocation;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using static Tests.CloudflareProxyTestHost;

namespace Tests;

/// <summary>
/// Drives <see cref="ICurrentIpLocation"/> through <c>UseCloudflareProxy()</c> on a test server, so each case reads the
/// location the way an endpoint does: after the proxy verified, or refused to verify, the request.
/// </summary>
public sealed class CloudflareCurrentIpLocationTests : TestBase
{
    private const string _Visitor = "203.0.113.7";
    private const string _BeforeProxy = "before-proxy";
    private const string _AfterProxy = "after-proxy";

    private static readonly IpLocation _CairoFromDatabase = new()
    {
        CountryCode = "EG",
        CountryName = "Egypt",
        SubdivisionCode = "C",
        SubdivisionName = "Cairo Governorate",
        City = "Cairo",
        PostalCode = "11511",
        Latitude = 30.0588,
        Longitude = 31.2268,
        AccuracyRadiusKilometers = 20,
        TimeZone = "Africa/Cairo",
        AutonomousSystemNumber = 8452,
        AutonomousSystemOrganization = "TE Data",
    };

    private static readonly IpLocation _NewYorkFromDatabase = new()
    {
        CountryCode = "US",
        CountryName = "United States",
        SubdivisionCode = "NY",
        SubdivisionName = "New York",
        City = "New York",
        PostalCode = "10001",
        Latitude = 40.7128,
        Longitude = -74.006,
        AccuracyRadiusKilometers = 50,
        TimeZone = "America/New_York",
        AutonomousSystemNumber = 60729,
        AutonomousSystemOrganization = "Tor exit relay host",
    };

    [Fact]
    public void should_return_null_outside_an_http_request()
    {
        var geolocator = new StubGeolocator((_Visitor, _CairoFromDatabase));
        var location = new CloudflareCurrentIpLocation(
            new HttpContextAccessor { HttpContext = null },
            Options.Create(new CloudflareGeolocationOptions()),
            geolocator
        );

        location.Current.Should().BeNull();
        geolocator.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task should_return_null_for_an_unverified_request_when_no_geolocator_is_registered()
    {
        await using var app = await _StartAsync(
            CloudflareGeolocationFallbackMode.EnrichWithGeolocator,
            geolocator: null
        );

        var context = await _SendAsync(app, Stranger, _SpoofedHeaders);

        _Location(context).Should().BeNull();
    }

    [Theory]
    [InlineData(CloudflareGeolocationFallbackMode.FallbackWhenUnavailable)]
    [InlineData(CloudflareGeolocationFallbackMode.EnrichWithGeolocator)]
    public async Task should_locate_an_unverified_peer_through_the_geolocator_and_ignore_its_cloudflare_headers(
        CloudflareGeolocationFallbackMode mode
    )
    {
        var geolocator = new StubGeolocator((Stranger, _CairoFromDatabase));
        await using var app = await _StartAsync(mode, geolocator);

        // A dual-stack socket reports the IPv4 peer as ::ffff:a.b.c.d; the geolocator is asked for the IPv4 form.
        var context = await _SendAsync(app, "::ffff:" + Stranger, _SpoofedHeaders);

        context.GetCloudflareRequest()!.IsFromCloudflare.Should().BeFalse();
        _Location(context).Should().Be(_CairoFromDatabase);
        geolocator.Calls.Should().Equal(IPAddress.Parse(Stranger));
    }

    [Fact]
    public async Task should_ignore_the_cloudflare_headers_of_an_unverified_peer_under_cloudflare_only()
    {
        var geolocator = new StubGeolocator((Stranger, _CairoFromDatabase));
        await using var app = await _StartAsync(CloudflareGeolocationFallbackMode.CloudflareOnly, geolocator);

        var context = await _SendAsync(app, Stranger, _SpoofedHeaders);

        _Location(context).Should().BeNull();
        geolocator.Calls.Should().BeEmpty();
    }

    [Theory]
    [InlineData("ar-EG")]
    [InlineData("de-DE")]
    public async Task should_read_every_value_of_a_verified_request_whatever_the_culture(string culture)
    {
        await using var app = await _StartAsync(
            CloudflareGeolocationFallbackMode.CloudflareOnly,
            geolocator: null,
            before: pipeline =>
                pipeline.Use(
                    (context, next) =>
                    {
                        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
                        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);

                        return next(context);
                    }
                )
        );

        var context = await _SendAsync(
            app,
            EdgeIpv4,
            headers =>
            {
                headers[CloudflareHeaders.IpCountry] = "EG";
                headers[CloudflareHeaders.IpCity] = "Cairo";
                headers[CloudflareHeaders.Region] = "Cairo Governorate";
                headers[CloudflareHeaders.RegionCode] = "C";
                headers[CloudflareHeaders.PostalCode] = "11511";
                headers[CloudflareHeaders.IpLatitude] = "30.04440";
                headers[CloudflareHeaders.IpLongitude] = "31.23570";
                headers[CloudflareHeaders.Timezone] = "Africa/Cairo";
            }
        );

        _Location(context)
            .Should()
            .Be(
                new IpLocation
                {
                    CountryCode = "EG",
                    SubdivisionCode = "C",
                    SubdivisionName = "Cairo Governorate",
                    City = "Cairo",
                    PostalCode = "11511",
                    Latitude = 30.0444,
                    Longitude = 31.2357,
                    TimeZone = "Africa/Cairo",
                }
            );
    }

    [Theory]
    [InlineData(CloudflareGeolocationFallbackMode.FallbackWhenUnavailable)]
    [InlineData(CloudflareGeolocationFallbackMode.EnrichWithGeolocator)]
    public async Task should_take_only_the_network_owner_from_the_geolocator_for_a_tor_exit_node(
        CloudflareGeolocationFallbackMode mode
    )
    {
        var geolocator = new StubGeolocator((_Visitor, _NewYorkFromDatabase));
        await using var app = await _StartAsync(mode, geolocator);

        var context = await _SendAsync(app, EdgeIpv4, headers => headers[CloudflareHeaders.IpCountry] = "T1");

        context.GetCloudflareRequest()!.IsTorExitNode.Should().BeTrue();
        _Location(context)
            .Should()
            .Be(
                new IpLocation
                {
                    AutonomousSystemNumber = _NewYorkFromDatabase.AutonomousSystemNumber,
                    AutonomousSystemOrganization = _NewYorkFromDatabase.AutonomousSystemOrganization,
                }
            );
    }

    [Fact]
    public async Task should_keep_the_cloudflare_values_of_a_tor_exit_node_and_add_only_the_network_owner()
    {
        var geolocator = new StubGeolocator((_Visitor, _NewYorkFromDatabase));
        await using var app = await _StartAsync(CloudflareGeolocationFallbackMode.EnrichWithGeolocator, geolocator);

        var context = await _SendAsync(
            app,
            EdgeIpv4,
            headers =>
            {
                headers[CloudflareHeaders.IpCountry] = "t1";
                headers[CloudflareHeaders.Timezone] = "Europe/Berlin";
            }
        );

        _Location(context)
            .Should()
            .Be(
                new IpLocation
                {
                    TimeZone = "Europe/Berlin",
                    AutonomousSystemNumber = _NewYorkFromDatabase.AutonomousSystemNumber,
                    AutonomousSystemOrganization = _NewYorkFromDatabase.AutonomousSystemOrganization,
                }
            );
    }

    [Fact]
    public async Task should_return_null_for_a_tor_exit_node_when_the_geolocator_has_no_network_owner()
    {
        var geolocator = new StubGeolocator(
            (_Visitor, _NewYorkFromDatabase with { AutonomousSystemNumber = null, AutonomousSystemOrganization = null })
        );
        await using var app = await _StartAsync(CloudflareGeolocationFallbackMode.EnrichWithGeolocator, geolocator);

        var context = await _SendAsync(app, EdgeIpv4, headers => headers[CloudflareHeaders.IpCountry] = "T1");

        context.GetCloudflareRequest()!.IsTorExitNode.Should().BeTrue();
        _Location(context).Should().BeNull();
    }

    [Fact]
    public async Task should_map_the_unknown_country_marker_to_no_country_without_marking_tor()
    {
        await using var app = await _StartAsync(CloudflareGeolocationFallbackMode.CloudflareOnly, geolocator: null);

        var unknown = await _SendAsync(app, EdgeIpv4, headers => headers[CloudflareHeaders.IpCountry] = "XX");
        var unknownWithCity = await _SendAsync(
            app,
            EdgeIpv4,
            headers =>
            {
                headers[CloudflareHeaders.IpCountry] = "XX";
                headers[CloudflareHeaders.IpCity] = "Alexandria";
            }
        );

        unknown.GetCloudflareRequest()!.IsTorExitNode.Should().BeFalse();
        _Location(unknown).Should().BeNull();
        _Location(unknownWithCity).Should().Be(new IpLocation { City = "Alexandria" });
    }

    [Fact]
    public async Task should_take_only_the_network_owner_when_cloudflare_sends_a_place_with_an_unknown_country()
    {
        var geolocator = new StubGeolocator((_Visitor, _NewYorkFromDatabase));
        await using var app = await _StartAsync(CloudflareGeolocationFallbackMode.EnrichWithGeolocator, geolocator);

        var context = await _SendAsync(
            app,
            EdgeIpv4,
            headers =>
            {
                headers[CloudflareHeaders.IpCountry] = "XX";
                headers[CloudflareHeaders.IpCity] = "Alexandria";
            }
        );

        _Location(context)
            .Should()
            .Be(
                new IpLocation
                {
                    City = "Alexandria",
                    AutonomousSystemNumber = _NewYorkFromDatabase.AutonomousSystemNumber,
                    AutonomousSystemOrganization = _NewYorkFromDatabase.AutonomousSystemOrganization,
                }
            );
    }

    [Fact]
    public async Task should_fill_the_database_place_and_normalize_country_case_when_cloudflare_sent_only_a_matching_country()
    {
        var geolocator = new StubGeolocator((_Visitor, _CairoFromDatabase));
        await using var app = await _StartAsync(CloudflareGeolocationFallbackMode.EnrichWithGeolocator, geolocator);

        var context = await _SendAsync(app, EdgeIpv4, headers => headers[CloudflareHeaders.IpCountry] = "eg");

        _Location(context).Should().Be(_CairoFromDatabase);
    }

    [Theory]
    [InlineData(CloudflareHeaders.RegionCode, "GZ")]
    [InlineData(CloudflareHeaders.Region, "Giza Governorate")]
    [InlineData(CloudflareHeaders.IpCity, "Giza")]
    [InlineData(CloudflareHeaders.PostalCode, "12511")]
    public async Task should_keep_cloudflare_place_details_without_mixing_in_the_database_place(
        string header,
        string value
    )
    {
        var geolocator = new StubGeolocator((_Visitor, _CairoFromDatabase));
        await using var app = await _StartAsync(CloudflareGeolocationFallbackMode.EnrichWithGeolocator, geolocator);

        var context = await _SendAsync(
            app,
            EdgeIpv4,
            headers =>
            {
                headers[CloudflareHeaders.IpCountry] = "EG";
                headers[header] = value;
            }
        );

        // When Cloudflare sent any sub-country place detail, only country name, time zone, and network owner come
        // from the database so a city or point never inherits another city's postal code, governorate, or coordinates.
        var location = _Location(context)!;
        location.CountryCode.Should().Be("EG");
        location.CountryName.Should().Be(_CairoFromDatabase.CountryName);
        location.TimeZone.Should().Be(_CairoFromDatabase.TimeZone);
        location.AutonomousSystemNumber.Should().Be(_CairoFromDatabase.AutonomousSystemNumber);
        location.AutonomousSystemOrganization.Should().Be(_CairoFromDatabase.AutonomousSystemOrganization);
        location.Latitude.Should().BeNull();
        location.Longitude.Should().BeNull();
        location.AccuracyRadiusKilometers.Should().BeNull();
        location
            .SubdivisionCode.Should()
            .Be(string.Equals(header, CloudflareHeaders.RegionCode, StringComparison.Ordinal) ? value : null);
        location
            .SubdivisionName.Should()
            .Be(string.Equals(header, CloudflareHeaders.Region, StringComparison.Ordinal) ? value : null);
        location
            .City.Should()
            .Be(string.Equals(header, CloudflareHeaders.IpCity, StringComparison.Ordinal) ? value : null);
        location
            .PostalCode.Should()
            .Be(string.Equals(header, CloudflareHeaders.PostalCode, StringComparison.Ordinal) ? value : null);
    }

    [Fact]
    public async Task should_keep_cloudflare_coordinates_without_mixing_in_the_database_place()
    {
        var geolocator = new StubGeolocator((_Visitor, _CairoFromDatabase));
        await using var app = await _StartAsync(CloudflareGeolocationFallbackMode.EnrichWithGeolocator, geolocator);

        var context = await _SendAsync(
            app,
            EdgeIpv4,
            headers =>
            {
                headers[CloudflareHeaders.IpCountry] = "EG";
                headers[CloudflareHeaders.IpLatitude] = "31.2001";
                headers[CloudflareHeaders.IpLongitude] = "29.9187";
            }
        );

        _Location(context)
            .Should()
            .Be(
                new IpLocation
                {
                    CountryCode = "EG",
                    CountryName = _CairoFromDatabase.CountryName,
                    Latitude = 31.2001,
                    Longitude = 29.9187,
                    TimeZone = _CairoFromDatabase.TimeZone,
                    AutonomousSystemNumber = _CairoFromDatabase.AutonomousSystemNumber,
                    AutonomousSystemOrganization = _CairoFromDatabase.AutonomousSystemOrganization,
                }
            );
    }

    [Fact]
    public async Task should_take_only_the_network_owner_when_the_geolocator_names_another_country()
    {
        var geolocator = new StubGeolocator((_Visitor, _NewYorkFromDatabase));
        await using var app = await _StartAsync(CloudflareGeolocationFallbackMode.EnrichWithGeolocator, geolocator);

        var context = await _SendAsync(
            app,
            EdgeIpv4,
            headers =>
            {
                headers[CloudflareHeaders.IpCountry] = "DE";
                headers[CloudflareHeaders.IpCity] = "Berlin";
            }
        );

        _Location(context)
            .Should()
            .Be(
                new IpLocation
                {
                    CountryCode = "DE",
                    City = "Berlin",
                    AutonomousSystemNumber = _NewYorkFromDatabase.AutonomousSystemNumber,
                    AutonomousSystemOrganization = _NewYorkFromDatabase.AutonomousSystemOrganization,
                }
            );
    }

    [Fact]
    public async Task should_not_ask_the_geolocator_when_cloudflare_sent_a_location_under_fallback_when_unavailable()
    {
        var geolocator = new StubGeolocator((_Visitor, _CairoFromDatabase));
        await using var app = await _StartAsync(CloudflareGeolocationFallbackMode.FallbackWhenUnavailable, geolocator);

        var located = await _SendAsync(app, EdgeIpv4, headers => headers[CloudflareHeaders.IpCountry] = "EG");

        _Location(located).Should().Be(new IpLocation { CountryCode = "EG" });
        geolocator.Calls.Should().BeEmpty();

        // A verified request without location headers (the Managed Transform is off) falls back.
        var bare = await _SendAsync(app, EdgeIpv4, _ => { });

        _Location(bare).Should().Be(_CairoFromDatabase);
        geolocator.Calls.Should().Equal(IPAddress.Parse(_Visitor));
    }

    [Fact]
    public async Task should_return_the_cloudflare_location_when_the_geolocator_does_not_know_the_address()
    {
        var geolocator = new StubGeolocator();
        await using var app = await _StartAsync(CloudflareGeolocationFallbackMode.EnrichWithGeolocator, geolocator);

        var context = await _SendAsync(app, EdgeIpv4, headers => headers[CloudflareHeaders.IpCountry] = "EG");

        _Location(context).Should().Be(new IpLocation { CountryCode = "EG" });
        geolocator.Calls.Should().ContainSingle();
    }

    [Theory]
    [InlineData("95", "31.2357")]
    [InlineData("-91", "31.2357")]
    [InlineData("30.0444", "181")]
    [InlineData("30.0444", "-181")]
    [InlineData("NaN", "31.2357")]
    [InlineData("Infinity", "31.2357")]
    [InlineData("30.0444", "-Infinity")]
    [InlineData("1e400", "31.2357")]
    public async Task should_drop_coordinates_that_are_out_of_range_or_not_finite(string latitude, string longitude)
    {
        await using var app = await _StartAsync(CloudflareGeolocationFallbackMode.CloudflareOnly, geolocator: null);

        var context = await _SendAsync(
            app,
            EdgeIpv4,
            headers =>
            {
                headers[CloudflareHeaders.IpCountry] = "EG";
                headers[CloudflareHeaders.IpLatitude] = latitude;
                headers[CloudflareHeaders.IpLongitude] = longitude;
            }
        );

        var feature = context.GetCloudflareRequest()!;
        (feature.Latitude is null || feature.Longitude is null).Should().BeTrue();
        _Location(context).Should().Be(new IpLocation { CountryCode = "EG" });
    }

    [Theory]
    [InlineData("90", "180")]
    [InlineData("-90", "-180")]
    public async Task should_keep_coordinates_on_the_range_limits(string latitude, string longitude)
    {
        await using var app = await _StartAsync(CloudflareGeolocationFallbackMode.CloudflareOnly, geolocator: null);

        var context = await _SendAsync(
            app,
            EdgeIpv4,
            headers =>
            {
                headers[CloudflareHeaders.IpLatitude] = latitude;
                headers[CloudflareHeaders.IpLongitude] = longitude;
            }
        );

        var location = _Location(context)!;
        location.Latitude.Should().Be(double.Parse(latitude, CultureInfo.InvariantCulture));
        location.Longitude.Should().Be(double.Parse(longitude, CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task should_not_let_a_read_before_the_proxy_decide_the_location_read_after_it()
    {
        var geolocator = new StubGeolocator(
            (EdgeIpv4, new IpLocation { CountryCode = "US", AutonomousSystemNumber = 13335 }),
            (_Visitor, _CairoFromDatabase)
        );
        await using var app = await _StartAsync(
            CloudflareGeolocationFallbackMode.EnrichWithGeolocator,
            geolocator,
            before: pipeline =>
                pipeline.Use(
                    (context, next) =>
                    {
                        context.Items[_BeforeProxy] = context
                            .RequestServices.GetRequiredService<ICurrentIpLocation>()
                            .Current;

                        return next(context);
                    }
                )
        );

        var context = await _SendAsync(app, EdgeIpv4, headers => headers[CloudflareHeaders.IpCountry] = "EG");

        // Before the proxy, the peer is the Cloudflare edge itself; after it, the verified visitor.
        ((IpLocation?)context.Items[_BeforeProxy])!
            .AutonomousSystemNumber.Should()
            .Be(13335);
        _Location(context).Should().Be(_CairoFromDatabase);
    }

    [Fact]
    public async Task should_look_up_once_per_request_when_read_again_with_the_same_inputs()
    {
        var geolocator = new StubGeolocator((_Visitor, _CairoFromDatabase));
        await using var app = await _StartAsync(
            CloudflareGeolocationFallbackMode.EnrichWithGeolocator,
            geolocator,
            after: context =>
                context.Items["second"] = context.RequestServices.GetRequiredService<ICurrentIpLocation>().Current
        );

        var context = await _SendAsync(app, EdgeIpv4, headers => headers[CloudflareHeaders.IpCountry] = "EG");

        context.Items["second"].Should().BeSameAs(_Location(context));
        geolocator.Calls.Should().ContainSingle();
    }

    private static void _SpoofedHeaders(IHeaderDictionary headers)
    {
        headers[CloudflareHeaders.ConnectingIp] = "1.2.3.4";
        headers[CloudflareHeaders.Ray] = "fake-CAI";
        headers[CloudflareHeaders.IpCountry] = "US";
        headers[CloudflareHeaders.IpCity] = "Ashburn";
    }

    private static IpLocation? _Location(HttpContext context) => (IpLocation?)context.Items[_AfterProxy];

    private async Task<HttpContext> _SendAsync(WebApplication app, string peer, Action<IHeaderDictionary> headers)
    {
        return await app.SendAsync(
            peer,
            request =>
            {
                // A verified request takes the visitor's address from CF-Connecting-IP; a spoofing case sets its own.
                request.Headers[CloudflareHeaders.ConnectingIp] = _Visitor;
                headers(request.Headers);
            },
            cancellationToken: AbortToken
        );
    }

    private async Task<WebApplication> _StartAsync(
        CloudflareGeolocationFallbackMode mode,
        IIpGeolocator? geolocator,
        Action<WebApplication>? before = null,
        Action<HttpContext>? after = null
    )
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddHeadlessCloudflare(cloudflare =>
            cloudflare.UseCloudflareProxy().UseCloudflareGeolocation(options => options.FallbackMode = mode)
        );

        if (geolocator is not null)
        {
            builder.Services.AddSingleton(geolocator);
        }

        var app = builder.Build();
        before?.Invoke(app);
        app.UseCloudflareProxy();
        app.Run(context =>
        {
            context.Items[_AfterProxy] = context.RequestServices.GetRequiredService<ICurrentIpLocation>().Current;
            after?.Invoke(context);

            return Task.CompletedTask;
        });
        await app.StartAsync(AbortToken);

        return app;
    }

    /// <summary>Answers from a fixed table, as a local database would, and records every address it is asked for.</summary>
    private sealed class StubGeolocator(params (string Address, IpLocation Location)[] entries) : IIpGeolocator
    {
        private readonly Dictionary<IPAddress, IpLocation> _entries = entries.ToDictionary(
            static entry => IPAddress.Parse(entry.Address),
            static entry => entry.Location
        );

        private readonly Lock _lock = new();
        private readonly List<IPAddress> _calls = [];

        public IReadOnlyList<IPAddress> Calls
        {
            get
            {
                lock (_lock)
                {
                    return [.. _calls];
                }
            }
        }

        public IpLocation? Locate(IPAddress address)
        {
            lock (_lock)
            {
                _calls.Add(address);
            }

            return _entries.GetValueOrDefault(address);
        }
    }
}
