// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.UnitOfWork.Internal;

/// <summary>
/// The caller's block as <see cref="UnitOfWorkRunner" /> runs it, whatever delegate shape it arrived in. Each shape is
/// a struct, and the runner is generic over it, so handing the block down to the attempt allocates nothing: a lambda
/// that wraps the caller's delegate would cost every call a closure and a delegate.
/// </summary>
internal interface IUnitOfWorkBlock<TResult>
{
    Task<TResult> InvokeAsync(IUnitOfWork unitOfWork, CancellationToken cancellationToken);
}

/// <summary>A block that returns a result.</summary>
internal readonly struct ResultBlock<TResult>(Func<IUnitOfWork, CancellationToken, Task<TResult>> operation)
    : IUnitOfWorkBlock<TResult>
{
    public Task<TResult> InvokeAsync(IUnitOfWork unitOfWork, CancellationToken cancellationToken)
    {
        return operation(unitOfWork, cancellationToken);
    }
}

/// <summary>A block without a result. It answers <see langword="true" />, which no caller sees.</summary>
internal readonly struct VoidBlock(Func<IUnitOfWork, CancellationToken, Task> operation) : IUnitOfWorkBlock<bool>
{
    public async Task<bool> InvokeAsync(IUnitOfWork unitOfWork, CancellationToken cancellationToken)
    {
        await operation(unitOfWork, cancellationToken).ConfigureAwait(false);

        return true;
    }
}

/// <summary>A block that takes the caller's state and returns a result.</summary>
internal readonly struct StateResultBlock<TState, TResult>(
    TState state,
    Func<IUnitOfWork, TState, CancellationToken, Task<TResult>> operation
) : IUnitOfWorkBlock<TResult>
{
    public Task<TResult> InvokeAsync(IUnitOfWork unitOfWork, CancellationToken cancellationToken)
    {
        return operation(unitOfWork, state, cancellationToken);
    }
}

/// <summary>A block that takes the caller's state, without a result.</summary>
internal readonly struct StateVoidBlock<TState>(
    TState state,
    Func<IUnitOfWork, TState, CancellationToken, Task> operation
) : IUnitOfWorkBlock<bool>
{
    public async Task<bool> InvokeAsync(IUnitOfWork unitOfWork, CancellationToken cancellationToken)
    {
        await operation(unitOfWork, state, cancellationToken).ConfigureAwait(false);

        return true;
    }
}
