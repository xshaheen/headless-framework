// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using Headless.Testing.Tests;
using Headless.Tus;
using Headless.Tus.Internal;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using tusdotnet.Stores;

namespace Tests.Endpoint;

public sealed class TusCapacityTests : TestBase
{
    [Fact]
    public async Task should_refuse_a_create_with_507_when_the_store_has_no_room()
    {
        // given
        await using var host = await _StartAsync(static directory => new CapacityDiskStore(directory)
        {
            Refuse = true,
        });
        using var capture = new TusMeterCapture(host.Services.GetRequiredService<IMeterFactory>());

        // when
        using var response = await host.CreateAsync(10);

        // then - the store created nothing and the refusal is counted at its own stage
        response.StatusCode.Should().Be(HttpStatusCode.InsufficientStorage);
        (await response.Content.ReadAsStringAsync(AbortToken)).Should().Contain("no room");
        Directory.EnumerateFiles(host.Directory).Should().BeEmpty();
        var refused = capture.Of(TusMetrics.UploadsRefusedName).Should().ContainSingle().Subject;
        refused.Tag(TusMetrics.TagStage).Should().Be(TusMetrics.StageCapacity);
    }

    [Fact]
    public async Task should_create_and_reserve_the_declared_length_when_the_store_has_room()
    {
        // given
        CapacityDiskStore? store = null;
        await using var host = await _StartAsync(directory => store = new CapacityDiskStore(directory));

        // when
        using var response = await host.CreateAsync(10);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        store!.Reserved.Should().Equal(10L);
    }

    [Fact]
    public async Task should_reserve_the_endpoint_max_size_for_a_deferred_length()
    {
        // given
        CapacityDiskStore? store = null;
        await using var host = await _StartAsync(directory => store = new CapacityDiskStore(directory));

        // when
        using var response = await host.CreateAsync(uploadLength: null);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        store!.Reserved.Should().Equal(TusEndpointTestHost.DefaultMaxSize);
    }

    [Fact]
    public async Task should_not_ask_the_store_for_room_when_a_rule_already_refused_the_create()
    {
        // given - the endpoint requires a file name the request does not send
        CapacityDiskStore? store = null;
        await using var host = await TusEndpointTestHost.StartAsync(
            new TusEndpointTestHostSetup
            {
                CreateStore = directory => store = new CapacityDiskStore(directory),
                ConfigureTus = static (tus, disk) =>
                    tus.UseStore(disk)
                        .AddUploadEndpoint(static options =>
                        {
                            options.MaxSize = TusEndpointTestHost.DefaultMaxSize;
                            options.RequiredMetadata.Add("filename");
                        }),
            },
            AbortToken
        );

        // when
        using var response = await host.CreateAsync(10);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        store!.Reserved.Should().BeEmpty();
    }

    private static Task<TusEndpointTestHost> _StartAsync(Func<string, TusDiskStore> createStore)
    {
        return TusEndpointTestHost.StartAsync(new TusEndpointTestHostSetup { CreateStore = createStore }, AbortToken);
    }

    /// <summary>A disk store that answers the endpoint's capacity question as the scenario sets it.</summary>
    private sealed class CapacityDiskStore(string directory) : TusDiskStore(directory), ITusCapacityStore
    {
        public bool Refuse { get; init; }

        public ConcurrentQueue<long> Reserved { get; } = new();

        public ValueTask<string?> ReserveCapacityAsync(
            HttpContext context,
            long bytes,
            CancellationToken cancellationToken
        )
        {
            if (Refuse)
            {
                return ValueTask.FromResult<string?>("The store has no room for this upload.");
            }

            Reserved.Enqueue(bytes);

            return ValueTask.FromResult<string?>(null);
        }
    }
}
