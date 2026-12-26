// Copyright (c) Mahmoud Shaheen. All rights reserved.

// Context for the examples in docs/llms/unit-of-work.md: the namespace of the unit of work, the services and values an
// example calls, and placeholder application types the examples name but do not declare. An example that declares a
// type of the same name uses its own.

global using Headless.UnitOfWork;
using Headless.Caching;
using Headless.Jobs;
using Headless.Messaging;
using Headless.Primitives;
using Headless.Settings;
using Microsoft.EntityFrameworkCore;

namespace DocsPrelude
{
    public abstract partial class Ambient
    {
        protected IUnitOfWorkFactory factory = null!;
        protected MyDbContext db = null!;
        protected global::Npgsql.NpgsqlConnection connection = null!;
        protected global::Npgsql.NpgsqlDataSource dataSource = null!;
        protected ICache cache = null!;
        protected IJobScheduler scheduler = null!;
        protected StockService stock = null!;
        protected string key = "";
        protected OrderId orderId = null!;
        protected Guid accountId;
        protected Guid previousReminderId;
        protected decimal amount;
        protected DateTimeOffset dueAt;

        protected ValueTask<bool> CanReserveAsync(OrderId id, CancellationToken cancellationToken) => new(true);
    }

    public sealed partial class AppDbContext
    {
        public DbSet<Order> Orders => Set<Order>();
    }

    public sealed class MyDbContext(DbContextOptions<MyDbContext> options) : DbContext(options)
    {
        public DbSet<Order> Orders => Set<Order>();

        public DbSet<Reservation> Reservations => Set<Reservation>();

        public DbSet<Account> Accounts => Set<Account>();

        public DbSet<Payment> Payments => Set<Payment>();
    }

    public static class BillingSettings
    {
        public static readonly Setting<int> GracePeriodDays = new("Billing.GracePeriodDays", SettingScope.Tenant);
    }

    public sealed record OrderId(Guid Value);

    public sealed class Order(OrderId id)
    {
        public OrderId Id { get; } = id;
    }

    public sealed class Reservation(OrderId id)
    {
        public OrderId Id { get; } = id;
    }

    public sealed class Account
    {
        public Guid Id { get; init; }

        public void Withdraw(decimal amount) { }
    }

    public sealed class Payment
    {
        public Guid Id { get; init; }

        public PaymentStatus Status { get; private set; }

        public void Record(PaymentStatus outcome) => Status = outcome;
    }

    public enum PaymentStatus
    {
        Approved,
        Declined,
    }

    public static class PaymentErrors
    {
        public static ConflictError Declined() => new("payments:declined", "The payment was declined.");
    }

    public sealed class StockService
    {
        public Task<Result> ReserveAsync(OrderId id, CancellationToken cancellationToken) =>
            Task.FromResult(Result.Success);
    }

    public sealed record PlaceOrder(OrderId OrderId);

    public sealed record OrderPlaced(OrderId OrderId);

    public sealed record ExpireReservation(OrderId OrderId);

    public sealed record ReleaseReservation(OrderId OrderId);

    public sealed record MoneyWithdrawn(Guid AccountId, decimal Amount);

    public sealed record AccountDebited(Guid AccountId);

    public static class OrderTopics
    {
        public static readonly CommittedTopic<OrderPlaced> Placed = new("orders.placed");
    }

    public static class AccountTopics
    {
        public static readonly CommittedTopic<MoneyWithdrawn> Withdrawn = new("accounts.withdrawn");

        public static readonly CommittedTopic<AccountDebited> Debited = new("accounts.debited");
    }
}
