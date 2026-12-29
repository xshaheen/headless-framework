// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.UnitOfWork;

/// <summary>
/// The hand-ended form of a resource-less unit, for framework packages that hold a unit open across store calls
/// and for tests that hold two units at once. Applications have only <c>RunAsync</c>.
/// </summary>
internal static class UnitOfWorkFactoryBeginExtensions
{
    extension(IUnitOfWorkFactory factory)
    {
        /// <summary>Opens a resource-less unit the caller completes, rolls back, or disposes.</summary>
        /// <exception cref="InvalidOperationException">The factory is not the one <c>AddUnitOfWork()</c> registers.</exception>
        public ValueTask<IUnitOfWork> BeginAsync(CancellationToken cancellationToken = default)
        {
            return factory is UnitOfWorkFactory owned
                ? owned.BeginAsync(cancellationToken)
                : throw new InvalidOperationException(
                    $"A resource-less unit of work needs the factory AddUnitOfWork() registers, not '{factory.GetType().FullName}'."
                );
        }
    }
}
