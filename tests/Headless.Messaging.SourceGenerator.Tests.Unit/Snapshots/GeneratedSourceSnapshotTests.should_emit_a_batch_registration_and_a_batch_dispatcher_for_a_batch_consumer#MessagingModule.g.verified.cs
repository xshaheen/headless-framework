//HintName: MessagingModule.g.cs
//Messaging readonly auto-generated file.
#pragma warning disable CS1591 // Missing XML comment for publicly visible type or member

namespace Messaging.SourceGenerator.Tests
{
    /// <summary>Generated Messaging registration for this assembly. Add it with <c>AddModule&lt;MessagingModule&gt;()</c>.</summary>
    public sealed class MessagingModule : global::Headless.Messaging.IMessagingModule
    {
        private MessagingModule() { }

        static void global::Headless.Messaging.IMessagingModule.Register(global::Headless.Messaging.MessagingCatalogBuilder catalog)
        {
            catalog.AddBusBatchConsumer<global::Sales.Batches.OrderProjection, global::Sales.Batches.Order>("sales.order-projection", everyInstance: false, dispatch: DispatchBatch_Sales_Batches_OrderProjection);
            catalog.AddQueueBatchConsumer<global::Sales.Batches.LineImport, global::Sales.Batches.OrderLine>("sales.line-import", dispatch: DispatchBatch_Sales_Batches_LineImport, failurePolicy: static () => new global::Sales.Batches.ProjectionPolicy());
            catalog.AddQueueBatchConsumer<global::Sales.Batches.LineImport, global::Sales.Batches.OrderNote>("sales.line-import", dispatch: DispatchBatch_Sales_Batches_LineImport, failurePolicy: static () => new global::Sales.Batches.ProjectionPolicy());
        }

        private static global::Microsoft.Extensions.DependencyInjection.ObjectFactory<global::Sales.Batches.OrderProjection> Activator_Sales_Batches_OrderProjection;

        private static global::Sales.Batches.OrderProjection Create_Sales_Batches_OrderProjection(global::System.IServiceProvider services, out bool created)
        {
            var registered = global::Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetService<global::Sales.Batches.OrderProjection>(services);
            created = registered is null;
            return registered ?? (Activator_Sales_Batches_OrderProjection ??= global::Microsoft.Extensions.DependencyInjection.ActivatorUtilities.CreateFactory<global::Sales.Batches.OrderProjection>(global::System.Type.EmptyTypes))(services, null);
        }

        private static async global::System.Threading.Tasks.ValueTask DispatchBatch_Sales_Batches_OrderProjection(global::System.IServiceProvider services, global::Headless.Messaging.ConsumeBatchContext context, global::System.Threading.CancellationToken cancellationToken)
        {
            var consumer = Create_Sales_Batches_OrderProjection(services, out var created);
            try
            {
                await ((global::Headless.Messaging.IConsumerLifecycle)consumer).OnStartingAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    switch (context)
                    {
                        case global::Headless.Messaging.ConsumeBatchContext<global::Sales.Batches.Order> typed:
                            await ((global::Headless.Messaging.IConsumeBatch<global::Sales.Batches.Order>)consumer).ConsumeAsync(typed, cancellationToken).ConfigureAwait(false);
                            return;
                        default:
                            throw new global::System.InvalidOperationException("Consumer Sales.Batches.OrderProjection does not consume batches of " + context.MessageType.FullName + ".");
                    }
                }
                finally
                {
                    try
                    {
                        await ((global::Headless.Messaging.IConsumerLifecycle)consumer).OnStoppingAsync(cancellationToken).ConfigureAwait(false);
                    }
                    #pragma warning disable ERP022 // A failing stop hook must not mask the delivery's outcome; the hook logs its own failures.
                    catch
                    {
                        // The delivery's own outcome wins.
                    }
                    #pragma warning restore ERP022
                }
            }
            finally
            {
                if (created)
                {
                    await ((global::System.IAsyncDisposable)consumer).DisposeAsync().ConfigureAwait(false);
                }
            }
        }

        private static global::Microsoft.Extensions.DependencyInjection.ObjectFactory<global::Sales.Batches.LineImport> Activator_Sales_Batches_LineImport;

        private static global::Sales.Batches.LineImport Create_Sales_Batches_LineImport(global::System.IServiceProvider services, out bool created)
        {
            var registered = global::Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetService<global::Sales.Batches.LineImport>(services);
            created = registered is null;
            return registered ?? (Activator_Sales_Batches_LineImport ??= global::Microsoft.Extensions.DependencyInjection.ActivatorUtilities.CreateFactory<global::Sales.Batches.LineImport>(global::System.Type.EmptyTypes))(services, null);
        }

        private static async global::System.Threading.Tasks.ValueTask DispatchBatch_Sales_Batches_LineImport(global::System.IServiceProvider services, global::Headless.Messaging.ConsumeBatchContext context, global::System.Threading.CancellationToken cancellationToken)
        {
            var consumer = Create_Sales_Batches_LineImport(services, out _);
            switch (context)
            {
                case global::Headless.Messaging.ConsumeBatchContext<global::Sales.Batches.OrderLine> typed:
                    await ((global::Headless.Messaging.IConsumeBatch<global::Sales.Batches.OrderLine>)consumer).ConsumeAsync(typed, cancellationToken).ConfigureAwait(false);
                    return;
                case global::Headless.Messaging.ConsumeBatchContext<global::Sales.Batches.OrderNote> typed:
                    await ((global::Headless.Messaging.IConsumeBatch<global::Sales.Batches.OrderNote>)consumer).ConsumeAsync(typed, cancellationToken).ConfigureAwait(false);
                    return;
                default:
                    throw new global::System.InvalidOperationException("Consumer Sales.Batches.LineImport does not consume batches of " + context.MessageType.FullName + ".");
            }
        }
    }
}
