// Copyright (c) Mahmoud Shaheen. All rights reserved.

// Context for the examples in docs/llms/distributed-locks.md: the namespaces of the Headless packages the guide documents,
// the services and values an example calls, and placeholder application types the examples name but do not declare. An
// example that declares a type of the same name uses its own.

global using Headless.DistributedLocks;
global using Headless.DistributedLocks.PostgreSql;
global using Headless.DistributedLocks.SqlServer;
global using Headless.Messaging;
global using Headless.Primitives;
global using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace DocsPrelude
{
    public abstract partial class Ambient
    {
        protected HeadlessDistributedLocksSetupBuilder setup = null!;
        protected IDistributedLock locks = null!;
        protected IDistributedLock lockProvider = null!;
        protected IDistributedReadWriteLock readerWriterLocks = null!;
        protected IDistributedSemaphoreProvider semaphoreProvider = null!;
        protected IUnitOfWorkFactory factory = null!;
        protected IUnitOfWork unit = null!;
        protected DistributedLockAcquireOptions options = null!;
        protected global::Npgsql.NpgsqlConnection connection = null!;
        protected global::Npgsql.NpgsqlDataSource dataSource = null!;
        protected AppDbContext db = null!;
        protected DbContextEventData eventData = null!;
        protected Guid orderId;
        protected Guid otherOrderId;
        protected Guid walletId;
        protected Guid fromWalletId;
        protected Guid toWalletId;
        protected Guid ledgerId;
    }

    public static class OrderLocks
    {
        public static readonly LockKey<Guid> Order = new("order");
        public static readonly LockKey<Guid> Customer = new("customer");
    }

    public static class WalletLocks
    {
        public static readonly LockKey<Guid> Wallet = new("wallet");
        public static readonly LockKey<Guid> Ledger = new("ledger");
        public static readonly LockKey<string> Journal = new("journal");
    }

    public static class CatalogLocks
    {
        public static readonly LockKey Prices = new("catalog.prices");
        public static readonly LockKey Inventory = new("catalog.inventory");
    }

    public static class DownstreamLocks
    {
        public static readonly LockKey<string> Api = new("downstream");
    }

    public static class AuditLocks
    {
        public static readonly LockKey Chain = new("audit-chain");
    }
}
