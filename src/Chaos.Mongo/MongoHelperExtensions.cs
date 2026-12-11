// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo;

using MongoDB.Driver;

/// <summary>
/// Extensions for <see cref="IMongoHelper"/>.
/// </summary>
public static class MongoHelperExtensions
{
    /// <summary>
    /// Acquires a distributed lock in MongoDB with automatic retry on contention.
    /// </summary>
    /// <remarks>
    /// This method will retry indefinitely until the lock is acquired or the <paramref name="cancellationToken"/> is
    /// cancelled.
    /// The lock is automatically released when the returned <see cref="IMongoLock"/> is disposed.
    /// If the lock is not explicitly released, it will automatically expire after <paramref name="leaseTime"/>.
    /// </remarks>
    /// <param name="helper">The MongoDB helper instance.</param>
    /// <param name="lockName">The name of the lock to acquire.</param>
    /// <param name="leaseTime">Optional lease duration. Defaults to <see cref="MongoDefaults.LockLeaseTime"/>.</param>
    /// <param name="retryDelay">Optional delay between retry attempts. Defaults to <see cref="MongoDefaults.LockRetryDelay"/>.</param>
    /// <param name="cancellationToken">Optional cancellation token to stop lock acquisition attempts.</param>
    /// <returns>A lock instance that must be disposed to release the lock.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="helper"/> or <paramref name="lockName"/> is null.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="lockName"/> is empty or whitespace.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown when <paramref name="leaseTime"/> is shorter than one millisecond. Also thrown when retrying a
    /// contended lock with a <paramref name="retryDelay"/> outside the range supported by
    /// <see cref="Task.Delay(TimeSpan, CancellationToken)"/>. The default helper also throws when the lease expiration
    /// would exceed <see cref="DateTime.MaxValue"/>.
    /// </exception>
    /// <exception cref="OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is cancelled.</exception>
    public static async Task<IMongoLock> AcquireLockAsync(this IMongoHelper helper,
                                                          String lockName,
                                                          TimeSpan? leaseTime = null,
                                                          TimeSpan? retryDelay = null,
                                                          CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(helper);
        ArgumentException.ThrowIfNullOrWhiteSpace(lockName);

        retryDelay ??= MongoDefaults.LockRetryDelay;

        // Retry until lock is acquired or cancellation requested
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var lockInstance = await helper.TryAcquireLockAsync(lockName, leaseTime, cancellationToken);
            if (lockInstance is not null)
                return lockInstance;

            // Lock not available, wait and retry
            await Task.Delay(retryDelay.Value, cancellationToken);
        }
    }

    /// <summary>
    /// Executes code within a MongoDB transaction with automatic retry on transient errors.
    /// </summary>
    /// <remarks>
    /// When <paramref name="callback"/> returns normally with the transaction still active, the driver attempts to
    /// commit it. If the callback aborts through <see cref="IClientSessionHandle"/> and returns normally, the task
    /// can complete successfully after the abort.
    /// When transient errors are encountered the transaction will be retried. This only works if
    /// <paramref name="callback"/> does not suppress <see cref="MongoException"/>s.
    /// </remarks>
    /// <param name="helper">The MongoDB helper instance.</param>
    /// <param name="callback">Code to execute within the transaction.</param>
    /// <param name="transactionOptions">Optional transaction options.</param>
    /// <param name="cancellationToken">Optional cancellation token.</param>
    /// <typeparam name="TResult">Type of the return value.</typeparam>
    /// <returns>Value returned by <paramref name="callback"/>.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="helper"/> or <paramref name="callback"/> is null.</exception>
    // Both ExecuteInTransactionAsync overloads already shipped with these optional parameters under the name
    // ExecuteInTransaction; the rename makes PublicApiAnalyzers re-check the pre-existing overload shape as if it
    // were new.
#pragma warning disable RS0026
    public static async Task<TResult> ExecuteInTransactionAsync<TResult>(this IMongoHelper helper,
                                                                         Func<IMongoHelper, IClientSessionHandle, CancellationToken, Task<TResult>> callback,
                                                                         TransactionOptions? transactionOptions = null,
                                                                         CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(helper);
        ArgumentNullException.ThrowIfNull(callback);

        using var session = await helper.Client.StartSessionAsync(cancellationToken: cancellationToken);
        return await session.WithTransactionAsync(
            async (sessionHandle, token) => await callback.Invoke(helper, sessionHandle, token),
            transactionOptions,
            cancellationToken);
    }
#pragma warning restore RS0026

    /// <summary>
    /// Executes code within a MongoDB transaction with automatic retry on transient errors.
    /// </summary>
    /// <remarks>
    /// When <paramref name="callback"/> returns normally with the transaction still active, the driver attempts to
    /// commit it. If the callback aborts through <see cref="IClientSessionHandle"/> and returns normally, the task
    /// can complete successfully after the abort.
    /// When transient errors are encountered the transaction will be retried. This only works if
    /// <paramref name="callback"/> does not suppress <see cref="MongoException"/>s.
    /// </remarks>
    /// <param name="helper">The MongoDB helper instance.</param>
    /// <param name="callback">Code to execute within the transaction.</param>
    /// <param name="transactionOptions">Optional transaction options.</param>
    /// <param name="cancellationToken">Optional cancellation token.</param>
    /// <returns>
    /// A task that represents the transaction operation, including any retries. It completes successfully after the
    /// transaction commits or the callback aborts it and returns normally.
    /// </returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="helper"/> or <paramref name="callback"/> is null.</exception>
#pragma warning disable RS0026
    public static async Task ExecuteInTransactionAsync(this IMongoHelper helper,
                                                       Func<IMongoHelper, IClientSessionHandle, CancellationToken, Task> callback,
                                                       TransactionOptions? transactionOptions = null,
                                                       CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(helper);
        ArgumentNullException.ThrowIfNull(callback);

        using var session = await helper.Client.StartSessionAsync(cancellationToken: cancellationToken);
        await session.WithTransactionAsync<Object?>(
            async (sessionHandle, token) =>
            {
                await callback.Invoke(helper, sessionHandle, token);
                return null;
            },
            transactionOptions,
            cancellationToken);
    }
#pragma warning restore RS0026

    /// <summary>
    /// Attempts to start a MongoDB client session, returning <c>null</c> when starting the session fails with a
    /// <see cref="MongoException"/>.
    /// </summary>
    /// <param name="helper">The MongoDB helper instance.</param>
    /// <param name="options">Optional session options.</param>
    /// <param name="cancellationToken">Optional cancellation token.</param>
    /// <returns>A client session if successful, or <c>null</c> if a <see cref="MongoException"/> occurs.</returns>
    /// <remarks>
    ///     <para>
    ///     A returned handle confirms that the client created a session. The server may reject a subsequent operation
    ///     if it does not support sessions.
    ///     </para>
    ///     <para>
    ///     Only a <see cref="MongoException"/> while starting the session yields <c>null</c>; all other exceptions
    ///     (such as <see cref="ArgumentNullException"/>, <see cref="OperationCanceledException"/>, and
    ///     <see cref="TimeoutException"/>) propagate.
    ///     </para>
    ///     <para>
    ///     The caller is responsible for disposing the returned session.
    ///     </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="helper"/> is null.</exception>
    public static async Task<IClientSessionHandle?> TryStartSessionAsync(this IMongoHelper helper,
                                                                         ClientSessionOptions? options = null,
                                                                         CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(helper);

        try
        {
            return await helper.Client.StartSessionAsync(options, cancellationToken);
        }
        catch (MongoException)
        {
            return null;
        }
    }

    /// <summary>
    /// Attempts to start a MongoDB transaction, returning <c>null</c> when starting the session fails with a
    /// <see cref="MongoException"/> or when starting the transaction fails.
    /// </summary>
    /// <param name="helper">The MongoDB helper instance.</param>
    /// <param name="sessionOptions">Optional session options.</param>
    /// <param name="transactionOptions">Optional transaction options.</param>
    /// <param name="cancellationToken">Optional cancellation token.</param>
    /// <returns>
    /// A client session with an active transaction if successful, or <c>null</c> if starting the session fails with
    /// a <see cref="MongoException"/> or starting the transaction fails.
    /// </returns>
    /// <remarks>
    ///     <para>
    ///     A returned handle confirms that the client started a transaction. The driver checks transaction support
    ///     using its current knowledge of the deployment. The server may reject a subsequent operation if the
    ///     deployment does not support transactions.
    ///     </para>
    ///     <para>
    ///     Only a <see cref="MongoException"/> while starting the session, or any exception from
    ///     <see cref="IClientSession.StartTransaction"/> (after disposing the session), yields <c>null</c>. All other
    ///     exceptions — such as <see cref="ArgumentNullException"/>, <see cref="OperationCanceledException"/>,
    ///     <see cref="TimeoutException"/>, or a session disposal failure — propagate.
    ///     </para>
    ///     <para>
    ///     If the session is created but the transaction fails to start, the session is automatically disposed.
    ///     The caller is responsible for disposing the returned session if not null.
    ///     </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="helper"/> is null.</exception>
    public static async Task<IClientSessionHandle?> TryStartTransactionAsync(this IMongoHelper helper,
                                                                             ClientSessionOptions? sessionOptions = null,
                                                                             TransactionOptions? transactionOptions = null,
                                                                             CancellationToken cancellationToken = default)
    {
        var session = await helper.TryStartSessionAsync(sessionOptions, cancellationToken);
        if (session is null)
        {
            return null;
        }

        try
        {
            session.StartTransaction(transactionOptions);
            return session;
        }
        catch
        {
            // there could be multiple reasons for this failure, dispose the session
            session.Dispose();
            return null;
        }
    }
}
