// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Hosting;

/// <summary>
/// The IDs of the production guard's rules. A host whose environment is <c>Production</c> fails to start while one of
/// these rules is triggered, unless the application acknowledges the ID with
/// <c>services.ConfigureProductionGuard(options =&gt; options.AllowInProduction(id))</c>.
/// </summary>
[PublicAPI]
public static class ProductionGuardRules
{
    /// <summary>
    /// <c>AddDeployStepsOnStartup()</c> or <c>TryAddDeployStepsOnStartup()</c> creates resources and runs seeders on
    /// every replica's start.
    /// </summary>
    public const string DeployStepsOnStartup = "Hosting.DeployStepsOnStartup";

    /// <summary>A <c>Headless.Emails.Dev</c> <c>UseDevelopment</c> sender writes emails to files instead of sending them.</summary>
    public const string EmailsDev = "Emails.Dev";

    /// <summary>A <c>Headless.Sms.Dev</c> <c>UseDevelopment</c> sender writes messages to files instead of sending them.</summary>
    public const string SmsDev = "Sms.Dev";

    /// <summary>
    /// A <c>Headless.PushNotifications.Dev</c> <c>UseDevelopment</c> sender writes notifications to files instead of
    /// sending them.
    /// </summary>
    public const string PushNotificationsDev = "PushNotifications.Dev";

    /// <summary>The <c>Headless.Messaging.InMemory</c> transport delivers messages only inside this process.</summary>
    public const string MessagingInMemoryTransport = "Messaging.InMemoryTransport";

    /// <summary>The <c>Headless.Messaging.Storage.InMemory</c> storage loses the outbox and inbox on restart.</summary>
    public const string MessagingInMemoryStorage = "Messaging.InMemoryStorage";

    /// <summary>
    /// Jobs keeps its in-memory persistence because no durable provider replaced it, so every job is lost on restart.
    /// </summary>
    public const string JobsInMemoryPersistence = "Jobs.InMemoryPersistence";

    /// <summary><c>Headless.Idempotency.InMemory</c> keeps idempotency records per process and loses them on restart.</summary>
    public const string IdempotencyInMemory = "Idempotency.InMemory";

    /// <summary><c>Headless.DistributedLocks.InMemory</c> locks only inside this process.</summary>
    public const string DistributedLocksInMemory = "DistributedLocks.InMemory";

    /// <summary><c>Headless.Fencing.InMemory</c> issues fencing tokens per process and loses them on restart.</summary>
    public const string FencingInMemory = "Fencing.InMemory";
}
