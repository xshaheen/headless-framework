// Copyright (c) Mahmoud Shaheen. All rights reserved.

// Context for the examples in docs/llms/mediator.md: the namespace of the Headless package the guide documents, the
// services and values an example calls, and placeholder application types the examples name but do not declare. An
// example that declares a type of the same name uses its own.

global using Headless.Mediator;

namespace Microsoft.Extensions.DependencyInjection
{
    // Mediator.SourceGenerator emits AddMediator into the application's own project. The harness does not run that
    // third-party generator, so this declares the one member of it the guide sets.
    public static class GeneratedMediatorStandIn
    {
        public static IServiceCollection AddMediator(
            this IServiceCollection services,
            Action<MediatorOptions> configure
        ) => services;
    }

    public sealed class MediatorOptions
    {
        public ServiceLifetime ServiceLifetime { get; set; }
    }
}

namespace DocsPrelude
{
    public abstract partial class Ambient
    {
        protected global::Mediator.IMediator mediator = null!;
        protected global::Headless.MultiTenancy.ICurrentTenant currentTenant = null!;
        protected string productId = "";
    }

    public sealed record CreateOrder(string ProductId) : global::Mediator.IRequest<CreateOrderResponse>;

    public sealed record CreateOrderResponse(Guid OrderId);
}
