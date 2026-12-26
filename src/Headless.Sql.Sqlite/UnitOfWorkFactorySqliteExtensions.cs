// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using System.Runtime.CompilerServices;
using Headless.Checks;
using Headless.Primitives;
using Headless.UnitOfWork.Internal;
using Microsoft.Data.Sqlite;
using Polly.Retry;

namespace Headless.UnitOfWork;

/// <summary>
/// Microsoft.Data.Sqlite entry points for the unit of work: <c>Enlist(connection, transaction)</c> (observed mode —
/// the caller commits, then calls <c>CompleteAsync</c>), <c>RunAsync(connection, …)</c> (begin → operation →
/// complete in one call, never replayed), and <c>RunAsync(connectionFactory, …)</c> (the same on a connection of
/// its own per attempt, replayable).
/// </summary>
/// <remarks>
/// Microsoft.Data.Sqlite exposes no commit edge to observe, so observed mode is explicit: after committing the transaction
/// the caller calls <see cref="IUnitOfWork.CompleteAsync" />, after rolling it back <see cref="IUnitOfWork.RollbackAsync" />.
/// A unit disposed without either after its transaction completed is logged by the factory as a forgotten
/// completion. A throwing operation rolls the unit back and discards the enlisted work. A closed connection is
/// opened for the unit's duration and closed again afterwards; an already-open connection is left open.
/// <para>
/// Only <c>RunAsync(connectionFactory, …)</c> replays, under <see cref="UnitOfWorkRetryOptions" /> or the call's own
/// <see cref="RetryStrategyOptions" />: each attempt takes a new connection from the factory, so a replay never runs
/// on the connection that just failed. Microsoft.Data.Sqlite ships no <c>DbDataSource</c>, hence the factory delegate.
/// <c>RunAsync(connection, …)</c> takes a connection the caller owns, so it never replays.
/// </para>
/// <para>
/// An owned unit begins its transaction <c>IMMEDIATE</c> (the driver does so for every level but
/// <see cref="IsolationLevel.ReadUncommitted" />, and runs them all serializable), so it holds the database write lock
/// from its first line: SQLite admits one writer per database file, and a deferred transaction that reads before it
/// writes fails with <c>SQLITE_BUSY</c> when another writer got there first.
/// </para>
/// <para>
/// Enlist and run bind the unit to the connection (<see cref="HeadlessDbConnectionUnitOfWorkExtensions.UnitOfWork" />), and
/// <c>RunAsync(connection, …)</c> on a connection that already carries a live unit joins it by default: the block runs
/// inside the owner's unit and neither commits nor rolls back, so a service that wraps its own work in
/// <c>RunAsync</c> composes under a caller that already opened the transaction. An <c>Enlist</c> on a bound
/// connection is refused instead, because two units cannot own one transaction.
/// </para>
/// <para>
/// Pass <see cref="UnitOfWorkScopeOption.RejectAmbient" /> to require ownership. In an owned block,
/// await <see cref="IUnitOfWork.RollbackAsync" /> and return immediately to discard the writes and return
/// a result without committing or replaying. A joined block must leave the owner's unit active.
/// </para>
/// <para>
/// A block that returns a failed <see cref="Result" /> or <see cref="Result{T}" /> rolls back as one that throws does,
/// and its result is returned without a replay. A block that joined a live unit cannot roll back, so its failure marks
/// the unit rollback-only (<see cref="IUnitOfWork.RollbackOnlyError" />): the owner then rolls back too, and throws
/// <see cref="UnitOfWorkRollbackOnlyException" /> when it returned a success. A failure inside a tuple, a record, or an
/// ASP.NET Core result is not seen.
/// </para>
/// </remarks>
[PublicAPI]
public static class UnitOfWorkFactorySqliteExtensions
{
    // Microsoft.Data.Sqlite waits for the database write lock synchronously inside the IMMEDIATE begin (see the class
    // remarks), so the begin yields first rather than block the caller's thread through that wait.
    private static readonly DbConnectionUnitOfWorkDriver<SqliteConnection> _Driver = new(yieldBeforeBegin: true);

    extension(IUnitOfWorkFactory factory)
    {
        /// <summary>
        /// Opens an owned unit on <paramref name="connection" /> at <see cref="IsolationLevel.ReadCommitted" /> that
        /// the caller ends by hand, opening the connection when it is closed. Framework stores and tests that hold a
        /// unit across calls use it; applications run a block through <c>RunAsync</c>.
        /// </summary>
        /// <exception cref="InvalidOperationException">The connection already carries an active unit of work.</exception>
        internal ValueTask<IUnitOfWork> BeginAsync(
            SqliteConnection connection,
            CancellationToken cancellationToken = default
        )
        {
            return factory.BeginAsync(connection, IsolationLevel.ReadCommitted, cancellationToken);
        }

        /// <summary>Opens a hand-ended owned unit on <paramref name="connection" /> at <paramref name="isolation" />.</summary>
        internal ValueTask<IUnitOfWork> BeginAsync(
            SqliteConnection connection,
            IsolationLevel isolation,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(factory);
            Argument.IsNotNull(connection);

            return _Driver.BeginAsync(factory, connection, isolation, cancellationToken);
        }

        /// <summary>
        /// Enlists an already-open SQLite transaction in observed mode: the caller commits (or rolls back) the
        /// transaction and then calls <c>CompleteAsync</c> (or <c>RollbackAsync</c>) on the returned unit.
        /// </summary>
        /// <param name="connection">The connection owning <paramref name="transaction" />.</param>
        /// <param name="transaction">The open transaction the unit observes.</param>
        /// <returns>The enlisted unit of work.</returns>
        /// <exception cref="InvalidOperationException">The connection already carries an active unit of work.</exception>
        public IUnitOfWork Enlist(SqliteConnection connection, SqliteTransaction transaction)
        {
            Argument.IsNotNull(factory);
            Argument.IsNotNull(connection);
            Argument.IsNotNull(transaction);

            return _Driver.Enlist(factory, connection, transaction);
        }

        /// <summary>
        /// Runs <paramref name="operation" /> as an owned unit of work on <paramref name="connection" />:
        /// begin → operation → <c>CompleteAsync</c>. A throwing operation rolls the unit back and rethrows; a
        /// drain fault after a durable commit is logged, never surfaced. When the connection already carries a
        /// live unit, the block joins it instead: it receives that unit, and commit or rollback stay with its
        /// owner; a block that ends the unit itself is refused once it returns. Never replays: the caller owns the
        /// connection, and replaying on a connection that just failed is pointless. Use
        /// <c>RunAsync(Func&lt;CancellationToken, ValueTask&lt;SqliteConnection&gt;&gt;, …)</c> for a replayable block.
        /// </summary>
        /// <param name="connection">The connection to operate on; opened when closed.</param>
        /// <param name="operation">The block receiving the unit and the caller's cancellation token.</param>
        /// <param name="cancellationToken">Cancellation token forwarded to begin, the operation, and commit.</param>
        /// <exception cref="InvalidOperationException">A joined block completed, rolled back, or disposed the owner's unit.</exception>
        /// <remarks>Begins every unit at <see cref="IsolationLevel.ReadCommitted" />.</remarks>
        public Task RunAsync(
            SqliteConnection connection,
            Func<IUnitOfWork, CancellationToken, Task> operation,
            CancellationToken cancellationToken = default
        )
        {
            return factory.RunAsync(connection, operation, IsolationLevel.ReadCommitted, cancellationToken);
        }

        /// <summary>
        /// Runs <paramref name="operation" /> as an owned unit of work on <paramref name="connection" />:
        /// begin → operation → <c>CompleteAsync</c>. A throwing operation rolls the unit back and rethrows; a
        /// drain fault after a durable commit is logged, never surfaced. When the connection already carries a
        /// live unit, the block joins it instead: it receives that unit, and commit or rollback stay with its
        /// owner; a block that ends the unit itself is refused once it returns. Never replays: the caller owns the
        /// connection, and replaying on a connection that just failed is pointless. Use
        /// <c>RunAsync(Func&lt;CancellationToken, ValueTask&lt;SqliteConnection&gt;&gt;, …)</c> for a replayable block.
        /// </summary>
        /// <param name="connection">The connection to operate on; opened when closed.</param>
        /// <param name="operation">The block receiving the unit and the caller's cancellation token.</param>
        /// <param name="isolation">
        /// Transaction isolation level for a unit this call begins. When the call joins an already-bound unit, that
        /// unit's transaction must already run at this level or a stronger one, or the call throws before the block
        /// runs; a level at or below <see cref="IsolationLevel.ReadCommitted" /> always joins.
        /// </param>
        /// <param name="cancellationToken">Cancellation token forwarded to begin, the operation, and commit.</param>
        /// <exception cref="InvalidOperationException">
        /// A joined block completed, rolled back, or disposed the owner's unit, or the call joins a unit whose
        /// transaction runs at a weaker isolation level than <paramref name="isolation" />.
        /// </exception>
        public Task RunAsync(
            SqliteConnection connection,
            Func<IUnitOfWork, CancellationToken, Task> operation,
            IsolationLevel isolation,
            CancellationToken cancellationToken = default
        )
        {
            return factory.RunAsync(
                connection,
                operation,
                UnitOfWorkScopeOption.JoinIfActive,
                isolation,
                cancellationToken
            );
        }

        /// <summary>
        /// Runs <paramref name="operation" /> at <see cref="IsolationLevel.ReadCommitted" />.
        /// Use <see cref="UnitOfWorkScopeOption.RejectAmbient" /> when the block must own its transaction.
        /// </summary>
        /// <exception cref="InvalidOperationException">The resource is already bound and the call cannot join it, or a joined block ends the unit.</exception>
        /// <exception cref="System.ComponentModel.InvalidEnumArgumentException">The scope option is undefined.</exception>
        [OverloadResolutionPriority(-1)] // Keep positional default literals bound to the existing isolation overload.
        public Task RunAsync(
            SqliteConnection connection,
            Func<IUnitOfWork, CancellationToken, Task> operation,
            UnitOfWorkScopeOption scopeOption,
            CancellationToken cancellationToken = default
        )
        {
            return factory.RunAsync(
                connection,
                operation,
                scopeOption,
                IsolationLevel.ReadCommitted,
                cancellationToken
            );
        }

        /// <summary>
        /// Runs <paramref name="operation" /> at the requested isolation level.
        /// Use <see cref="UnitOfWorkScopeOption.RejectAmbient" /> when the block must own its transaction.
        /// </summary>
        /// <exception cref="InvalidOperationException">The resource is already bound and the call cannot join it, or a joined block ends the unit.</exception>
        /// <exception cref="System.ComponentModel.InvalidEnumArgumentException">The scope option is undefined.</exception>
        public Task RunAsync(
            SqliteConnection connection,
            Func<IUnitOfWork, CancellationToken, Task> operation,
            UnitOfWorkScopeOption scopeOption,
            IsolationLevel isolation,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(factory);
            Argument.IsNotNull(connection);
            Argument.IsNotNull(operation);

            return _Driver.RunAsync<VoidBlock, bool>(
                factory,
                connection,
                new VoidBlock(operation),
                scopeOption,
                isolation,
                cancellationToken
            );
        }

        /// <summary>
        /// Runs <paramref name="operation" /> as an owned unit of work on <paramref name="connection" /> and returns
        /// its result, with the same semantics as the result-less <c>RunAsync</c> overload. Never replays.
        /// </summary>
        /// <typeparam name="TResult">Type of the value returned by <paramref name="operation" />.</typeparam>
        /// <param name="connection">The connection to operate on; opened when closed.</param>
        /// <param name="operation">The block receiving the unit and the caller's cancellation token, returning a result.</param>
        /// <param name="cancellationToken">Cancellation token forwarded to begin, the operation, and commit.</param>
        /// <returns>The result produced by <paramref name="operation" />. A failed result rolls the unit back first.</returns>
        /// <exception cref="InvalidOperationException">A joined block completed, rolled back, or disposed the owner's unit.</exception>
        /// <remarks>Begins every unit at <see cref="IsolationLevel.ReadCommitted" />.</remarks>
        public Task<TResult> RunAsync<TResult>(
            SqliteConnection connection,
            Func<IUnitOfWork, CancellationToken, Task<TResult>> operation,
            CancellationToken cancellationToken = default
        )
        {
            return factory.RunAsync(connection, operation, IsolationLevel.ReadCommitted, cancellationToken);
        }

        /// <summary>
        /// Runs <paramref name="operation" /> as an owned unit of work on <paramref name="connection" /> and returns
        /// its result, with the same semantics as the result-less <c>RunAsync</c> overload. Never replays.
        /// </summary>
        /// <typeparam name="TResult">Type of the value returned by <paramref name="operation" />.</typeparam>
        /// <param name="connection">The connection to operate on; opened when closed.</param>
        /// <param name="operation">The block receiving the unit and the caller's cancellation token, returning a result.</param>
        /// <param name="isolation">
        /// Transaction isolation level for a unit this call begins. When the call joins an already-bound unit, that
        /// unit's transaction must already run at this level or a stronger one, or the call throws before the block
        /// runs; a level at or below <see cref="IsolationLevel.ReadCommitted" /> always joins.
        /// </param>
        /// <param name="cancellationToken">Cancellation token forwarded to begin, the operation, and commit.</param>
        /// <returns>The result produced by <paramref name="operation" />. A failed result rolls the unit back first.</returns>
        /// <exception cref="InvalidOperationException">
        /// A joined block completed, rolled back, or disposed the owner's unit, or the call joins a unit whose
        /// transaction runs at a weaker isolation level than <paramref name="isolation" />.
        /// </exception>
        public Task<TResult> RunAsync<TResult>(
            SqliteConnection connection,
            Func<IUnitOfWork, CancellationToken, Task<TResult>> operation,
            IsolationLevel isolation,
            CancellationToken cancellationToken = default
        )
        {
            return factory.RunAsync(
                connection,
                operation,
                UnitOfWorkScopeOption.JoinIfActive,
                isolation,
                cancellationToken
            );
        }

        /// <summary>
        /// Runs <paramref name="operation" /> at <see cref="IsolationLevel.ReadCommitted" />.
        /// Use <see cref="UnitOfWorkScopeOption.RejectAmbient" /> when the block must own its transaction.
        /// </summary>
        /// <exception cref="InvalidOperationException">The resource is already bound and the call cannot join it, or a joined block ends the unit.</exception>
        /// <exception cref="System.ComponentModel.InvalidEnumArgumentException">The scope option is undefined.</exception>
        [OverloadResolutionPriority(-1)] // Keep positional default literals bound to the existing isolation overload.
        public Task<TResult> RunAsync<TResult>(
            SqliteConnection connection,
            Func<IUnitOfWork, CancellationToken, Task<TResult>> operation,
            UnitOfWorkScopeOption scopeOption,
            CancellationToken cancellationToken = default
        )
        {
            return factory.RunAsync(
                connection,
                operation,
                scopeOption,
                IsolationLevel.ReadCommitted,
                cancellationToken
            );
        }

        /// <summary>
        /// Runs <paramref name="operation" /> at the requested isolation level.
        /// Use <see cref="UnitOfWorkScopeOption.RejectAmbient" /> when the block must own its transaction.
        /// </summary>
        /// <exception cref="InvalidOperationException">The resource is already bound and the call cannot join it, or a joined block ends the unit.</exception>
        /// <exception cref="System.ComponentModel.InvalidEnumArgumentException">The scope option is undefined.</exception>
        public Task<TResult> RunAsync<TResult>(
            SqliteConnection connection,
            Func<IUnitOfWork, CancellationToken, Task<TResult>> operation,
            UnitOfWorkScopeOption scopeOption,
            IsolationLevel isolation,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(factory);
            Argument.IsNotNull(connection);
            Argument.IsNotNull(operation);

            return _Driver.RunAsync<ResultBlock<TResult>, TResult>(
                factory,
                connection,
                new ResultBlock<TResult>(operation),
                scopeOption,
                isolation,
                cancellationToken
            );
        }

        /// <summary>
        /// Runs <paramref name="operation" /> as the overload without a state does, at
        /// <see cref="IsolationLevel.ReadCommitted" />, and hands it <paramref name="state" />. A <see langword="static" /> lambda
        /// can then reach the values it needs, and the call allocates no closure. Use it on a path that allocation
        /// measurements point at; the overloads that take an <see cref="IsolationLevel" />, a scope option, or a retry
        /// policy have no such form.
        /// </summary>
        /// <typeparam name="TState">Type of <paramref name="state" />; a tuple carries several values.</typeparam>
        /// <param name="connection">The connection to operate on; opened when closed.</param>
        /// <param name="state">The value handed to the block.</param>
        /// <param name="operation">The block receiving the unit, the state, and the caller's cancellation token.</param>
        /// <param name="cancellationToken">Cancellation token forwarded to begin, commit, and the operation.</param>
        /// <exception cref="InvalidOperationException">A joined block completed, rolled back, or disposed the owner's unit.</exception>
        [OverloadResolutionPriority(-1)] // Keep positional default literals bound to the existing isolation overload.
        public Task RunAsync<TState>(
            SqliteConnection connection,
            TState state,
            Func<IUnitOfWork, TState, CancellationToken, Task> operation,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(factory);
            Argument.IsNotNull(connection);
            Argument.IsNotNull(operation);

            return _Driver.RunAsync<StateVoidBlock<TState>, bool>(
                factory,
                connection,
                new StateVoidBlock<TState>(state, operation),
                UnitOfWorkScopeOption.JoinIfActive,
                IsolationLevel.ReadCommitted,
                cancellationToken
            );
        }

        /// <summary>
        /// Runs <paramref name="operation" /> with <paramref name="state" /> and returns its result, with the same
        /// semantics as the result-less <c>RunAsync</c> overload that takes a state.
        /// </summary>
        /// <typeparam name="TState">Type of <paramref name="state" />; a tuple carries several values.</typeparam>
        /// <typeparam name="TResult">Type of the value returned by <paramref name="operation" />.</typeparam>
        /// <param name="connection">The connection to operate on; opened when closed.</param>
        /// <param name="state">The value handed to the block.</param>
        /// <param name="operation">
        /// The block receiving the unit, the state, and the caller's cancellation token, returning a result.
        /// </param>
        /// <param name="cancellationToken">Cancellation token forwarded to begin, commit, and the operation.</param>
        /// <returns>The result produced by <paramref name="operation" />. A failed result rolls the unit back first.</returns>
        /// <exception cref="InvalidOperationException">A joined block completed, rolled back, or disposed the owner's unit.</exception>
        [OverloadResolutionPriority(-1)] // Keep positional default literals bound to the existing isolation overload.
        public Task<TResult> RunAsync<TState, TResult>(
            SqliteConnection connection,
            TState state,
            Func<IUnitOfWork, TState, CancellationToken, Task<TResult>> operation,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(factory);
            Argument.IsNotNull(connection);
            Argument.IsNotNull(operation);

            return _Driver.RunAsync<StateResultBlock<TState, TResult>, TResult>(
                factory,
                connection,
                new StateResultBlock<TState, TResult>(state, operation),
                UnitOfWorkScopeOption.JoinIfActive,
                IsolationLevel.ReadCommitted,
                cancellationToken
            );
        }

        /// <summary>
        /// Runs <paramref name="operation" /> as an owned unit of work on a connection taken from
        /// <paramref name="connectionFactory" /> for this call: connect → begin → operation → <c>CompleteAsync</c> →
        /// dispose the connection. A fault before the commit starts that the replay policy classifies as transient
        /// replays the whole block on a fresh connection, transaction, and unit; a fault once the commit has started,
        /// or after <see cref="IUnitOfWork.PreventRetry()" />, is never replayed and surfaces to the caller. A drain
        /// fault after a durable commit is logged, never surfaced.
        /// </summary>
        /// <param name="connectionFactory">
        /// Returns a NEW connection for each attempt, open or closed; a closed one is opened. The attempt owns and
        /// disposes it, so never return a shared or pooled-by-hand instance.
        /// </param>
        /// <param name="operation">
        /// The block receiving the attempt's unit, the attempt's open connection, and the caller's cancellation
        /// token. Issue every command on that connection, inside the unit's transaction. Do not keep the connection
        /// beyond the block: it is disposed when the attempt ends.
        /// </param>
        /// <param name="cancellationToken">Cancellation token forwarded to connect, begin, the operation, commit, and replay delays.</param>
        /// <exception cref="InvalidOperationException"><paramref name="connectionFactory" /> returned <see langword="null" />.</exception>
        /// <remarks>
        /// Begins every unit at <see cref="IsolationLevel.ReadCommitted" /> and replays under the host's
        /// <see cref="UnitOfWorkRetryOptions.RetryStrategy" />; replay is off when it is <see langword="null" />.
        /// </remarks>
        public Task RunAsync(
            Func<CancellationToken, ValueTask<SqliteConnection>> connectionFactory,
            Func<IUnitOfWork, SqliteConnection, CancellationToken, Task> operation,
            CancellationToken cancellationToken = default
        )
        {
            return factory.RunAsync(
                connectionFactory,
                operation,
                IsolationLevel.ReadCommitted,
                retry: null,
                cancellationToken
            );
        }

        /// <summary>
        /// Runs <paramref name="operation" /> as an owned unit of work on a connection taken from
        /// <paramref name="connectionFactory" /> for this call: connect → begin → operation → <c>CompleteAsync</c> →
        /// dispose the connection. A fault before the commit starts that the replay policy classifies as transient
        /// replays the whole block on a fresh connection, transaction, and unit; a fault once the commit has started,
        /// or after <see cref="IUnitOfWork.PreventRetry()" />, is never replayed and surfaces to the caller. A drain
        /// fault after a durable commit is logged, never surfaced.
        /// </summary>
        /// <param name="connectionFactory">
        /// Returns a NEW connection for each attempt, open or closed; a closed one is opened. The attempt owns and
        /// disposes it, so never return a shared or pooled-by-hand instance.
        /// </param>
        /// <param name="operation">
        /// The block receiving the attempt's unit, the attempt's open connection, and the caller's cancellation
        /// token. Issue every command on that connection, inside the unit's transaction. Do not keep the connection
        /// beyond the block: it is disposed when the attempt ends.
        /// </param>
        /// <param name="isolation">Transaction isolation level for every attempt.</param>
        /// <param name="cancellationToken">Cancellation token forwarded to connect, begin, the operation, commit, and replay delays.</param>
        /// <exception cref="InvalidOperationException"><paramref name="connectionFactory" /> returned <see langword="null" />.</exception>
        /// <remarks>
        /// Replays under the host's <see cref="UnitOfWorkRetryOptions.RetryStrategy" />; replay is off when it is
        /// <see langword="null" />.
        /// </remarks>
        public Task RunAsync(
            Func<CancellationToken, ValueTask<SqliteConnection>> connectionFactory,
            Func<IUnitOfWork, SqliteConnection, CancellationToken, Task> operation,
            IsolationLevel isolation,
            CancellationToken cancellationToken = default
        )
        {
            return factory.RunAsync(connectionFactory, operation, isolation, retry: null, cancellationToken);
        }

        /// <summary>
        /// Runs <paramref name="operation" /> as an owned unit of work on a connection taken from
        /// <paramref name="connectionFactory" /> for this call: connect → begin → operation → <c>CompleteAsync</c> →
        /// dispose the connection. A fault before the commit starts that the replay policy classifies as transient
        /// replays the whole block on a fresh connection, transaction, and unit; a fault once the commit has started,
        /// or after <see cref="IUnitOfWork.PreventRetry()" />, is never replayed and surfaces to the caller. A drain
        /// fault after a durable commit is logged, never surfaced.
        /// </summary>
        /// <param name="connectionFactory">
        /// Returns a NEW connection for each attempt, open or closed; a closed one is opened. The attempt owns and
        /// disposes it, so never return a shared or pooled-by-hand instance.
        /// </param>
        /// <param name="operation">
        /// The block receiving the attempt's unit, the attempt's open connection, and the caller's cancellation
        /// token. Issue every command on that connection, inside the unit's transaction. Do not keep the connection
        /// beyond the block: it is disposed when the attempt ends.
        /// </param>
        /// <param name="isolation">Transaction isolation level for every attempt.</param>
        /// <param name="retry">
        /// This call's replay policy; <see langword="null" /> uses the host's
        /// <see cref="UnitOfWorkRetryOptions.RetryStrategy" />, and replay is off when both are <see langword="null" />.
        /// </param>
        /// <param name="cancellationToken">Cancellation token forwarded to connect, begin, the operation, commit, and replay delays.</param>
        /// <exception cref="InvalidOperationException"><paramref name="connectionFactory" /> returned <see langword="null" />.</exception>
        public Task RunAsync(
            Func<CancellationToken, ValueTask<SqliteConnection>> connectionFactory,
            Func<IUnitOfWork, SqliteConnection, CancellationToken, Task> operation,
            IsolationLevel isolation,
            RetryStrategyOptions? retry,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(factory);
            Argument.IsNotNull(connectionFactory);
            Argument.IsNotNull(operation);

            return _Driver.RunPerAttemptConnectionAsync(
                factory,
                connectionFactory,
                operation,
                isolation,
                retry,
                cancellationToken
            );
        }

        /// <summary>
        /// Runs <paramref name="operation" /> as an owned unit of work on a connection taken from
        /// <paramref name="connectionFactory" /> and returns its result, with the same replay semantics as the
        /// result-less <c>RunAsync(Func&lt;CancellationToken, ValueTask&lt;SqliteConnection&gt;&gt;, …)</c> overload.
        /// </summary>
        /// <typeparam name="TResult">Type of the value returned by <paramref name="operation" />.</typeparam>
        /// <param name="connectionFactory">Returns a NEW connection for each attempt, open or closed; a closed one is opened.</param>
        /// <param name="operation">
        /// The block receiving the attempt's unit, the attempt's open connection, and the caller's cancellation
        /// token, returning a result. Do not keep the connection beyond the block.
        /// </param>
        /// <param name="cancellationToken">Cancellation token forwarded to connect, begin, the operation, commit, and replay delays.</param>
        /// <returns>The final block's result, including after an explicit rollback.</returns>
        /// <exception cref="InvalidOperationException"><paramref name="connectionFactory" /> returned <see langword="null" />.</exception>
        /// <remarks>
        /// Begins every unit at <see cref="IsolationLevel.ReadCommitted" /> and replays under the host's
        /// <see cref="UnitOfWorkRetryOptions.RetryStrategy" />; replay is off when it is <see langword="null" />.
        /// </remarks>
        public Task<TResult> RunAsync<TResult>(
            Func<CancellationToken, ValueTask<SqliteConnection>> connectionFactory,
            Func<IUnitOfWork, SqliteConnection, CancellationToken, Task<TResult>> operation,
            CancellationToken cancellationToken = default
        )
        {
            return factory.RunAsync(
                connectionFactory,
                operation,
                IsolationLevel.ReadCommitted,
                retry: null,
                cancellationToken
            );
        }

        /// <summary>
        /// Runs <paramref name="operation" /> as an owned unit of work on a connection taken from
        /// <paramref name="connectionFactory" /> and returns its result, with the same replay semantics as the
        /// result-less <c>RunAsync(Func&lt;CancellationToken, ValueTask&lt;SqliteConnection&gt;&gt;, …)</c> overload.
        /// </summary>
        /// <typeparam name="TResult">Type of the value returned by <paramref name="operation" />.</typeparam>
        /// <param name="connectionFactory">Returns a NEW connection for each attempt, open or closed; a closed one is opened.</param>
        /// <param name="operation">
        /// The block receiving the attempt's unit, the attempt's open connection, and the caller's cancellation
        /// token, returning a result. Do not keep the connection beyond the block.
        /// </param>
        /// <param name="isolation">Transaction isolation level for every attempt.</param>
        /// <param name="cancellationToken">Cancellation token forwarded to connect, begin, the operation, commit, and replay delays.</param>
        /// <returns>The final block's result, including after an explicit rollback.</returns>
        /// <exception cref="InvalidOperationException"><paramref name="connectionFactory" /> returned <see langword="null" />.</exception>
        /// <remarks>
        /// Replays under the host's <see cref="UnitOfWorkRetryOptions.RetryStrategy" />; replay is off when it is
        /// <see langword="null" />.
        /// </remarks>
        public Task<TResult> RunAsync<TResult>(
            Func<CancellationToken, ValueTask<SqliteConnection>> connectionFactory,
            Func<IUnitOfWork, SqliteConnection, CancellationToken, Task<TResult>> operation,
            IsolationLevel isolation,
            CancellationToken cancellationToken = default
        )
        {
            return factory.RunAsync(connectionFactory, operation, isolation, retry: null, cancellationToken);
        }

        /// <summary>
        /// Runs <paramref name="operation" /> as an owned unit of work on a connection taken from
        /// <paramref name="connectionFactory" /> and returns its result, with the same replay semantics as the
        /// result-less <c>RunAsync(Func&lt;CancellationToken, ValueTask&lt;SqliteConnection&gt;&gt;, …)</c> overload.
        /// </summary>
        /// <typeparam name="TResult">Type of the value returned by <paramref name="operation" />.</typeparam>
        /// <param name="connectionFactory">Returns a NEW connection for each attempt, open or closed; a closed one is opened.</param>
        /// <param name="operation">
        /// The block receiving the attempt's unit, the attempt's open connection, and the caller's cancellation
        /// token, returning a result. Do not keep the connection beyond the block.
        /// </param>
        /// <param name="isolation">Transaction isolation level for every attempt.</param>
        /// <param name="retry">
        /// This call's replay policy; <see langword="null" /> uses the host's
        /// <see cref="UnitOfWorkRetryOptions.RetryStrategy" />, and replay is off when both are <see langword="null" />.
        /// </param>
        /// <param name="cancellationToken">Cancellation token forwarded to connect, begin, the operation, commit, and replay delays.</param>
        /// <returns>The final block's result, including after an explicit rollback.</returns>
        /// <exception cref="InvalidOperationException"><paramref name="connectionFactory" /> returned <see langword="null" />.</exception>
        public Task<TResult> RunAsync<TResult>(
            Func<CancellationToken, ValueTask<SqliteConnection>> connectionFactory,
            Func<IUnitOfWork, SqliteConnection, CancellationToken, Task<TResult>> operation,
            IsolationLevel isolation,
            RetryStrategyOptions? retry,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(factory);
            Argument.IsNotNull(connectionFactory);
            Argument.IsNotNull(operation);

            return _Driver.RunPerAttemptConnectionAsync(
                factory,
                connectionFactory,
                operation,
                isolation,
                retry,
                cancellationToken
            );
        }
    }
}
