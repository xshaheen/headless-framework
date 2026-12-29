// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Messaging;

/// <summary>
/// One assembly's generated Messaging registration: the topics its project declares or references, and its
/// <see cref="BusConsumerAttribute"/> and <see cref="QueueConsumerAttribute"/> consumers. The build implements it on the class of
/// the project that declares <c>IModule</c>, which a host adds with <c>services.AddModule&lt;OrdersModule&gt;()</c>.
/// </summary>
/// <remarks>
/// An assembly whose module is not added contributes no consumers even when it is loaded. The settings of a message
/// contract are not part of the module: declare them with <c>Message(topic, lanes, version)</c>.
/// </remarks>
public interface IMessagingModule
{
    /// <summary>
    /// Adds this module's topics and consumers to one host's catalog. The Messaging setup calls it once per host for every added
    /// module; do not call it directly.
    /// </summary>
    /// <param name="catalog">The catalog of the host being built.</param>
    static abstract void Register(MessagingCatalogBuilder catalog);
}
