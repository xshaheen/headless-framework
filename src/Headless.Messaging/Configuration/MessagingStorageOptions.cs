// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.ConfigurationSchema;
using Headless.Hosting;

namespace Headless.Messaging;

/// <summary>
/// Storage-layer configuration shared by every messaging database provider. Messaging owns the
/// database naming, so a provider package never declares its own schema setting: PostgreSQL,
/// SQL Server, and both EF-context storage paths read the value configured here and each provider
/// validates it once against its own dialect's identifier rules.
/// </summary>
/// <remarks>
/// Configure it inside <c>AddHeadlessMessaging</c> with <c>setup.ConfigureStorage()</c>,
/// <c>setup.ConfigureStorage(options =&gt; options.Schema = "…")</c>, or
/// <c>setup.ConfigureStorage(configuration.GetSection("Headless:Messaging:Storage"))</c>. They register
/// in call order, so the last one applied wins.
/// </remarks>
[PublicAPI]
[ConfigurationSchema(SectionPath)]
public sealed class MessagingStorageOptions
{
    /// <summary>
    /// The canonical configuration section path for messaging storage options (<c>Headless:Messaging:Storage</c>).
    /// </summary>
    public const string SectionPath = "Headless:Messaging:Storage";

    /// <summary>
    /// Gets or sets the database schema that holds the messaging tables. Default:
    /// <see cref="HeadlessStorageDefaults.Schema"/> (<c>"headless"</c>), the schema every Headless feature shares.
    /// Validated at startup against the identifier rules of whichever storage provider is registered,
    /// so an invalid name fails the host rather than a later DDL statement.
    /// </summary>
    public string Schema { get; set; } = HeadlessStorageDefaults.Schema;
}
