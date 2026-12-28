// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using Headless.Domain;
using Headless.EntityFramework;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Tests;

/// <summary>
/// With the built-in dispatcher, a save synthesizes lifecycle events and opens a transaction only for events some
/// handler observes.
/// </summary>
public sealed class DomainEventGatingTests : TestBase
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_save_without_transaction_or_events_when_no_handler_is_registered(bool synchronous)
    {
        // given
        await using var harness = await Harness.CreateAsync(_ => { });
        var db = harness.CreateContext();
        var order = new Order { Id = Guid.CreateVersion7(), Name = "a" };
        order.Place();
        db.Add(order);

        // when
        _ = synchronous ? db.SaveChanges() : await db.SaveChangesAsync(AbortToken);

        // then
        harness.Transactions.Should().Be(0);
        harness.Detections.Should().Be(2);
        order.GetDomainEvents().Should().BeEmpty();
        (await harness.CreateContext().Set<Order>().CountAsync(AbortToken)).Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_dispatch_only_handled_lifecycle_event_inside_a_transaction(bool synchronous)
    {
        // given
        var recorder = new Recorder();
        await using var harness = await Harness.CreateAsync(services =>
        {
            services.AddSingleton(recorder);
            services.AddDomainEventHandler<EntityCreatedEventData<Order>, CreatedHandler>();
        });
        var db = harness.CreateContext();

        // when
        db.Add(new Order { Id = Guid.CreateVersion7(), Name = "a" });
        _ = synchronous ? db.SaveChanges() : await db.SaveChangesAsync(AbortToken);

        // then
        recorder.Created.Should().Be(1);
        recorder.SawTransaction.Should().BeTrue();
        harness.Transactions.Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_dispatch_explicit_event_inside_a_transaction_when_it_has_a_handler(bool synchronous)
    {
        // given
        var recorder = new Recorder();
        await using var harness = await Harness.CreateAsync(services =>
        {
            services.AddSingleton(recorder);
            services.AddDomainEventHandler<OrderPlaced, PlacedHandler>();
        });
        var db = harness.CreateContext();
        var order = new Order { Id = Guid.CreateVersion7(), Name = "a" };
        order.Place();

        // when
        db.Add(order);
        _ = synchronous ? db.SaveChanges() : await db.SaveChangesAsync(AbortToken);

        // then
        recorder.Placed.Should().Be(1);
        recorder.SawTransaction.Should().BeTrue();
        order.GetDomainEvents().Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_update_without_transaction_when_no_handler_is_registered(bool synchronous)
    {
        // given
        await using var harness = await Harness.CreateAsync(_ => { });
        var db = harness.CreateContext();
        var order = new Order { Id = Guid.CreateVersion7(), Name = "a" };
        db.Add(order);
        await db.SaveChangesAsync(AbortToken);
        harness.Transactions = 0;

        // when
        order.Name = "b";
        _ = synchronous ? db.SaveChanges() : await db.SaveChangesAsync(AbortToken);

        // then
        harness.Transactions.Should().Be(0);
        (await harness.CreateContext().Set<Order>().SingleAsync(AbortToken)).Name.Should().Be("b");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task should_dispatch_only_the_handled_update_event_inside_a_transaction(bool changed, bool synchronous)
    {
        // given
        var recorder = new Recorder();
        await using var harness = await Harness.CreateAsync(services =>
        {
            services.AddSingleton(recorder);

            if (changed)
            {
                services.AddDomainEventHandler<
                    EntityChangedEventData<Order>,
                    RecordingHandler<EntityChangedEventData<Order>>
                >();
            }
            else
            {
                services.AddDomainEventHandler<
                    EntityUpdatedEventData<Order>,
                    RecordingHandler<EntityUpdatedEventData<Order>>
                >();
            }
        });
        var db = harness.CreateContext();
        var order = new Order { Id = Guid.CreateVersion7(), Name = "a" };
        db.Add(order);
        await db.SaveChangesAsync(AbortToken);
        recorder.Payloads.Clear();

        // when
        order.Name = "b";
        _ = synchronous ? db.SaveChanges() : await db.SaveChangesAsync(AbortToken);

        // then
        recorder
            .Payloads.Should()
            .Equal(changed ? typeof(EntityChangedEventData<Order>) : typeof(EntityUpdatedEventData<Order>));
        recorder.SawTransaction.Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_dispatch_a_handled_delete_event_inside_a_transaction(bool synchronous)
    {
        // given
        var recorder = new Recorder();
        await using var harness = await Harness.CreateAsync(services =>
        {
            services.AddSingleton(recorder);
            services.AddDomainEventHandler<
                EntityDeletedEventData<Order>,
                RecordingHandler<EntityDeletedEventData<Order>>
            >();
        });
        var db = harness.CreateContext();
        var order = new Order { Id = Guid.CreateVersion7(), Name = "a" };
        db.Add(order);
        await db.SaveChangesAsync(AbortToken);

        // when
        db.Remove(order);
        _ = synchronous ? db.SaveChanges() : await db.SaveChangesAsync(AbortToken);

        // then
        recorder.Payloads.Should().Equal(typeof(EntityDeletedEventData<Order>));
        recorder.SawTransaction.Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_dispatch_lifecycle_events_to_open_generic_handler(bool synchronous)
    {
        // given
        var recorder = new Recorder();
        await using var harness = await Harness.CreateAsync(services =>
        {
            services.AddSingleton(recorder);
            services.AddDomainEventHandler(typeof(AnyEventHandler<>));
        });
        var db = harness.CreateContext();

        // when
        db.Add(new Order { Id = Guid.CreateVersion7(), Name = "a" });
        _ = synchronous ? db.SaveChanges() : await db.SaveChangesAsync(AbortToken);

        // then: created and changed both reach the open generic handler
        recorder.Any.Should().Be(2);
        harness.Transactions.Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_synthesize_and_dispatch_every_lifecycle_event_to_custom_dispatcher(bool synchronous)
    {
        // given
        var dispatcher = new CountingDispatcher();
        await using var harness = await Harness.CreateAsync(
            services => services.AddSingleton<IDomainEventDispatcher>(dispatcher),
            addDomainEvents: false
        );
        var db = harness.CreateContext();

        // when
        db.Add(new Order { Id = Guid.CreateVersion7(), Name = "a" });
        _ = synchronous ? db.SaveChanges() : await db.SaveChangesAsync(AbortToken);

        // then
        dispatcher
            .Payloads.Should()
            .ContainSingle(p => p is EntityCreatedEventData<Order>)
            .And.ContainSingle(p => p is EntityChangedEventData<Order>);
    }

    [Fact]
    public async Task should_dispatch_update_and_changed_events_when_only_a_complex_property_changes()
    {
        // given
        var recorder = new Recorder();
        await using var harness = await Harness.CreateAsync(services =>
        {
            services.AddSingleton(recorder);
            services.AddDomainEventHandler<
                EntityUpdatedEventData<ComplexOrder>,
                RecordingHandler<EntityUpdatedEventData<ComplexOrder>>
            >();
            services.AddDomainEventHandler<
                EntityChangedEventData<ComplexOrder>,
                RecordingHandler<EntityChangedEventData<ComplexOrder>>
            >();
        });
        var db = harness.CreateContext();
        var order = new ComplexOrder
        {
            Id = Guid.CreateVersion7(),
            Shipping = new ShippingInfo
            {
                City = "Cairo",
                Geo = new GeoPoint { Code = "EG" },
            },
            OptionalNote = null,
        };
        db.Add(order);
        await db.SaveChangesAsync(AbortToken);
        recorder.Payloads.Clear();

        // when — modify only a scalar inside a top-level complex property
        order.Shipping.City = "Alexandria";
        await db.SaveChangesAsync(AbortToken);

        // then
        recorder
            .Payloads.Should()
            .Equal(typeof(EntityUpdatedEventData<ComplexOrder>), typeof(EntityChangedEventData<ComplexOrder>));
        recorder.SawTransaction.Should().BeTrue();

        // when — modify only a scalar inside a nested complex property
        recorder.Payloads.Clear();
        order.Shipping.Geo.Code = "AE";
        await db.SaveChangesAsync(AbortToken);

        // then
        recorder
            .Payloads.Should()
            .Equal(typeof(EntityUpdatedEventData<ComplexOrder>), typeof(EntityChangedEventData<ComplexOrder>));

        // when — set a nullable complex property from null to a value, then back to null
        recorder.Payloads.Clear();
        order.OptionalNote = new OrderNote { Text = "fragile" };
        await db.SaveChangesAsync(AbortToken);
        recorder
            .Payloads.Should()
            .Equal(typeof(EntityUpdatedEventData<ComplexOrder>), typeof(EntityChangedEventData<ComplexOrder>));

        recorder.Payloads.Clear();
        order.OptionalNote = null;
        await db.SaveChangesAsync(AbortToken);
        recorder
            .Payloads.Should()
            .Equal(typeof(EntityUpdatedEventData<ComplexOrder>), typeof(EntityChangedEventData<ComplexOrder>));
    }

    [Fact]
    public async Task should_dispatch_update_and_changed_events_when_only_a_complex_collection_changes()
    {
        // given
        var recorder = new Recorder();
        await using var harness = await Harness.CreateAsync(services =>
        {
            services.AddSingleton(recorder);
            services.AddDomainEventHandler<
                EntityUpdatedEventData<ComplexOrder>,
                RecordingHandler<EntityUpdatedEventData<ComplexOrder>>
            >();
            services.AddDomainEventHandler<
                EntityChangedEventData<ComplexOrder>,
                RecordingHandler<EntityChangedEventData<ComplexOrder>>
            >();
        });
        var db = harness.CreateContext();
        var order = new ComplexOrder
        {
            Id = Guid.CreateVersion7(),
            Shipping = new ShippingInfo
            {
                City = "Cairo",
                Geo = new GeoPoint { Code = "EG" },
            },
            Tags = [new OrderTag { Label = "urgent" }],
            Manifest = new ShippingManifest { Stops = [new OrderTag { Label = "hub-1" }] },
        };
        db.Add(order);
        await db.SaveChangesAsync(AbortToken);

        // when — add an element to a top-level complex collection
        recorder.Payloads.Clear();
        order.Tags.Add(new OrderTag { Label = "priority" });
        await db.SaveChangesAsync(AbortToken);

        // then
        recorder
            .Payloads.Should()
            .Equal(typeof(EntityUpdatedEventData<ComplexOrder>), typeof(EntityChangedEventData<ComplexOrder>));

        // when — mutate a property on an existing complex collection element in place
        recorder.Payloads.Clear();
        order.Tags[0].Label = "standard";
        await db.SaveChangesAsync(AbortToken);

        // then
        recorder
            .Payloads.Should()
            .Equal(typeof(EntityUpdatedEventData<ComplexOrder>), typeof(EntityChangedEventData<ComplexOrder>));

        // when — mutate a nested complex property inside a complex collection element
        recorder.Payloads.Clear();
        order.Tags[0].Geo.Code = "SA";
        await db.SaveChangesAsync(AbortToken);

        // then
        recorder
            .Payloads.Should()
            .Equal(typeof(EntityUpdatedEventData<ComplexOrder>), typeof(EntityChangedEventData<ComplexOrder>));

        // when — mutate a nested complex collection inside a complex property
        recorder.Payloads.Clear();
        order.Manifest.Stops[0].Label = "hub-2";
        await db.SaveChangesAsync(AbortToken);

        // then
        recorder
            .Payloads.Should()
            .Equal(typeof(EntityUpdatedEventData<ComplexOrder>), typeof(EntityChangedEventData<ComplexOrder>));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_allow_run_async_replay_when_save_only_has_unhandled_domain_events(bool synchronous)
    {
        // given
        await using var harness = await Harness.CreateAsync(_ => { });
        var db = harness.CreateContext();
        var blockRuns = 0;

        // when
        await harness.UnitOfWorkFactory.RunAsync(
            db,
            async (_, ct) =>
            {
                blockRuns++;
                var order = new Order { Id = Guid.CreateVersion7(), Name = $"attempt-{blockRuns}" };
                order.Place();
                db.Add(order);

                if (synchronous)
                {
                    db.SaveChanges();
                }
                else
                {
                    await db.SaveChangesAsync(ct);
                }

                if (blockRuns == 1)
                {
                    throw new DbUpdateConcurrencyException("Simulated retryable conflict.");
                }
            },
            IsolationLevel.ReadCommitted,
            EntityFrameworkConflictRetry.Create(),
            AbortToken
        );

        // then
        blockRuns.Should().Be(2);
        var saved = await harness.CreateContext().Set<Order>().SingleAsync(AbortToken);
        saved.Name.Should().Be("attempt-2");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_prevent_run_async_replay_when_save_dispatches_a_handled_domain_event(bool synchronous)
    {
        // given
        var recorder = new Recorder();
        await using var harness = await Harness.CreateAsync(services =>
        {
            services.AddSingleton(recorder);
            services.AddDomainEventHandler<OrderPlaced, PlacedHandler>();
        });
        var db = harness.CreateContext();
        var conflict = new DbUpdateConcurrencyException("Simulated retryable conflict.");
        var blockRuns = 0;

        // when
        var act = async () =>
            await harness.UnitOfWorkFactory.RunAsync(
                db,
                async (_, ct) =>
                {
                    blockRuns++;
                    var order = new Order { Id = Guid.CreateVersion7(), Name = $"attempt-{blockRuns}" };
                    order.Place();
                    db.Add(order);

                    if (synchronous)
                    {
                        db.SaveChanges();
                    }
                    else
                    {
                        await db.SaveChangesAsync(ct);
                    }

                    throw conflict;
                },
                IsolationLevel.ReadCommitted,
                EntityFrameworkConflictRetry.Create(),
                AbortToken
            );

        // then
        (await act.Should().ThrowAsync<DbUpdateConcurrencyException>()).Which.Should().BeSameAs(conflict);
        blockRuns.Should().Be(1);
        recorder.Placed.Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_refuse_a_save_whose_event_has_a_handler_without_a_route(bool synchronous)
    {
        // given a handler registered as a plain service
        await using var harness = await Harness.CreateAsync(services =>
        {
            services.AddSingleton(new Recorder());
            services.AddScoped<IDomainEventHandler<EntityCreatedEventData<Order>>, CreatedHandler>();
        });
        var db = harness.CreateContext();
        db.Add(new Order { Id = Guid.CreateVersion7(), Name = "a" });

        // when
        var act = async () => synchronous ? db.SaveChanges() : await db.SaveChangesAsync(AbortToken);

        // then
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*AddDomainEventHandler<*");
        harness.Transactions.Should().Be(0);
        (await harness.CreateContext().Set<Order>().CountAsync(AbortToken)).Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_run_a_handler_registered_twice_once_in_a_save(bool synchronous)
    {
        // given
        var recorder = new Recorder();
        await using var harness = await Harness.CreateAsync(services =>
        {
            services.AddSingleton(recorder);
            services.AddDomainEventHandler<EntityCreatedEventData<Order>, CreatedHandler>();
            services.AddScoped<IDomainEventHandler<EntityCreatedEventData<Order>>, CreatedHandler>();
        });
        var db = harness.CreateContext();
        db.Add(new Order { Id = Guid.CreateVersion7(), Name = "a" });

        // when
        _ = synchronous ? db.SaveChanges() : await db.SaveChangesAsync(AbortToken);

        // then
        recorder.Created.Should().Be(1);
    }

    public sealed record OrderPlaced;

    public sealed class Order : AggregateRoot<Guid>
    {
        public string Name { get; set; } = "";

        public void Place() => AddDomainEvent(new OrderPlaced());
    }

    public sealed class ComplexOrder : AggregateRoot<Guid>
    {
        public ShippingInfo Shipping { get; set; } = new();

        public OrderNote? OptionalNote { get; set; }

        public List<OrderTag> Tags { get; set; } = [];

        public ShippingManifest Manifest { get; set; } = new();
    }

    public sealed class ShippingInfo
    {
        public string City { get; set; } = "";

        public GeoPoint Geo { get; set; } = new();
    }

    public sealed class GeoPoint
    {
        public string Code { get; set; } = "";
    }

    public sealed class OrderNote
    {
        public string Text { get; set; } = "";
    }

    public sealed class OrderTag
    {
        public string Label { get; set; } = "";

        public GeoPoint Geo { get; set; } = new();
    }

    public sealed class ShippingManifest
    {
        public List<OrderTag> Stops { get; set; } = [];
    }

    private sealed class Recorder
    {
        public int Created { get; set; }

        public int Placed { get; set; }

        public int Any { get; set; }

        public bool SawTransaction { get; set; }

        public List<Type> Payloads { get; } = [];
    }

    private sealed class RecordingHandler<T>(Recorder recorder, OrdersDbContext db) : IDomainEventHandler<T>
        where T : class
    {
        public ValueTask HandleAsync(EventContext<T> context, CancellationToken cancellationToken = default)
        {
            recorder.Payloads.Add(typeof(T));
            recorder.SawTransaction = db.Database.CurrentTransaction is not null;

            return ValueTask.CompletedTask;
        }
    }

    private sealed class CreatedHandler(Recorder recorder, OrdersDbContext db)
        : IDomainEventHandler<EntityCreatedEventData<Order>>
    {
        public ValueTask HandleAsync(
            EventContext<EntityCreatedEventData<Order>> context,
            CancellationToken cancellationToken = default
        )
        {
            recorder.Created++;
            recorder.SawTransaction = db.Database.CurrentTransaction is not null;

            return ValueTask.CompletedTask;
        }
    }

    private sealed class PlacedHandler(Recorder recorder, OrdersDbContext db) : IDomainEventHandler<OrderPlaced>
    {
        public ValueTask HandleAsync(EventContext<OrderPlaced> context, CancellationToken cancellationToken = default)
        {
            recorder.Placed++;
            recorder.SawTransaction = db.Database.CurrentTransaction is not null;

            return ValueTask.CompletedTask;
        }
    }

    private sealed class AnyEventHandler<T>(Recorder recorder) : IDomainEventHandler<T>
        where T : class
    {
        public ValueTask HandleAsync(EventContext<T> context, CancellationToken cancellationToken = default)
        {
            recorder.Any++;

            return ValueTask.CompletedTask;
        }
    }

    private sealed class CountingDispatcher : IDomainEventDispatcher
    {
        public List<object> Payloads { get; } = [];

        public ValueTask DispatchAsync<TPayload>(
            EventContext<TPayload> context,
            CancellationToken cancellationToken = default
        )
            where TPayload : class
        {
            Payloads.Add(context.Payload);

            return ValueTask.CompletedTask;
        }
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly SqliteConnection _connection = new("Data Source=:memory:");
        private readonly List<AsyncServiceScope> _scopes = [];
        private ServiceProvider _provider = null!;

        public int Transactions { get; set; }

        public int Detections { get; private set; }

        public IUnitOfWorkFactory UnitOfWorkFactory => _provider.GetRequiredService<IUnitOfWorkFactory>();

        public static async Task<Harness> CreateAsync(Action<IServiceCollection> configure, bool addDomainEvents = true)
        {
            var harness = new Harness();
            await harness._connection.OpenAsync(AbortToken);
            var services = new ServiceCollection();
            services.AddLogging();
            var builder = services.AddHeadlessDbContext<OrdersDbContext>(options =>
                options
                    .UseSqlite(harness._connection)
                    .LogTo(
                        (id, _) =>
                            id == RelationalEventId.TransactionStarted || id == CoreEventId.DetectChangesStarting,
                        data => harness._Count(data.EventId)
                    )
            );

            if (addDomainEvents)
            {
                builder.AddDomainEvents();
            }

            configure(services);
            harness._provider = services.BuildServiceProvider();
            await harness.CreateContext().Database.EnsureCreatedAsync(AbortToken);
            harness.Transactions = 0;
            harness.Detections = 0;

            return harness;
        }

        public OrdersDbContext CreateContext()
        {
            var scope = _provider.CreateAsyncScope();
            _scopes.Add(scope);

            return scope.ServiceProvider.GetRequiredService<OrdersDbContext>();
        }

        private void _Count(EventId eventId)
        {
            if (eventId == CoreEventId.DetectChangesStarting)
            {
                Detections++;
            }
            else
            {
                Transactions++;
            }
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var scope in _scopes)
            {
                await scope.DisposeAsync();
            }

            await _provider.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }

    public sealed class OrdersDbContext(DbContextOptions options) : HeadlessDbContext(options)
    {
        public DbSet<Order> Orders => Set<Order>();

        public DbSet<ComplexOrder> ComplexOrders => Set<ComplexOrder>();

        public override string DefaultSchema => "";

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);

            modelBuilder.Entity<ComplexOrder>(b =>
            {
                b.ComplexProperty(
                    x => x.Shipping,
                    s =>
                    {
                        s.ComplexProperty(x => x.Geo);
                    }
                );
                b.ComplexProperty(x => x.OptionalNote);
                b.ComplexCollection(
                    x => x.Tags,
                    t =>
                    {
                        t.ToJson();
                        t.ComplexProperty(x => x.Geo);
                    }
                );
                b.ComplexProperty(
                    x => x.Manifest,
                    m =>
                    {
                        m.ToJson();
                        m.ComplexCollection(
                            x => x.Stops,
                            s =>
                            {
                                s.ComplexProperty(x => x.Geo);
                            }
                        );
                    }
                );
            });
        }
    }
}
