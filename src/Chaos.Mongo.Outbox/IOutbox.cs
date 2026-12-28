// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.Outbox;

using MongoDB.Driver;

/// <summary>
/// Provides the ability to write typed outbox messages within a MongoDB transaction.
/// </summary>
/// <remarks>
/// The outbox guarantees that messages are persisted atomically within the same MongoDB transaction
/// as the originating write operation. An active transaction is required; the outbox will throw
/// if used without one.
/// </remarks>
public interface IOutbox
{
    /// <summary>
    /// Adds a typed message to the outbox within the caller's MongoDB transaction.
    /// </summary>
    /// <typeparam name="TPayload">
    /// The payload type. Must be registered via the builder API using <see cref="OutboxBuilder.WithMessage{TPayload}"/>.
    /// </typeparam>
    /// <param name="session">
    /// The caller's client session handle with an active transaction.
    /// The insert participates in this transaction.
    /// </param>
    /// <param name="payload">The message payload to store in the outbox.</param>
    /// <param name="correlationId">Optional correlation identifier for tracing across systems.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>A task that completes when the message has been inserted.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="session"/> or <paramref name="payload"/> is null.</exception>
    /// <exception cref="InvalidOperationException">
    /// Thrown when the session does not have an active transaction, or when <typeparamref name="TPayload"/>
    /// is not a registered payload type.
    /// </exception>
    Task AddMessageAsync<TPayload>(IClientSessionHandle session,
                                   TPayload payload,
                                   String? correlationId = null,
                                   CancellationToken cancellationToken = default)
        where TPayload : class;

    /// <summary>
    /// Adds several typed messages of one payload type to the outbox within the caller's MongoDB transaction.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///     Every implementation rejects a null <paramref name="session"/>, null <paramref name="payloads"/> and a null
    ///     payload before the first message is added, enumerates <paramref name="payloads"/> at most once and adds nothing
    ///     when it is empty.
    ///     </para>
    ///     <para>
    ///     The outboxes registered via the builder API add all messages through a single insert operation. They check the
    ///     transaction and the registration of <typeparamref name="TPayload"/> even when <paramref name="payloads"/> is
    ///     empty, and serialize all payloads before they insert anything.
    ///     </para>
    ///     <para>
    ///     The default implementation of this member calls <see cref="AddMessageAsync{TPayload}"/> for one payload after
    ///     the other, in order. The transaction and the registration are then only checked by those calls, so not at all
    ///     when <paramref name="payloads"/> is empty, and a call that fails leaves the messages of the earlier calls in
    ///     the transaction.
    ///     </para>
    /// </remarks>
    /// <typeparam name="TPayload">
    /// The payload type. Must be registered via the builder API using <see cref="OutboxBuilder.WithMessage{TPayload}"/>.
    /// </typeparam>
    /// <param name="session">
    /// The caller's client session handle with an active transaction.
    /// The insert participates in this transaction.
    /// </param>
    /// <param name="payloads">The message payloads to store in the outbox. May be empty.</param>
    /// <param name="correlationId">
    /// Optional correlation identifier for tracing across systems. It is stored with every message of the call.
    /// </param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>A task that completes when all messages have been inserted.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="session"/> or <paramref name="payloads"/> is null.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="payloads"/> contains a null payload.</exception>
    /// <exception cref="InvalidOperationException">
    /// Thrown when the session does not have an active transaction, or when <typeparamref name="TPayload"/>
    /// is not a registered payload type.
    /// </exception>
    async Task AddMessagesAsync<TPayload>(IClientSessionHandle session,
                                          IEnumerable<TPayload> payloads,
                                          String? correlationId = null,
                                          CancellationToken cancellationToken = default)
        where TPayload : class
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(payloads);

        foreach (var payload in OutboxPayloads.CopyValidated(payloads))
        {
            await AddMessageAsync(session, payload, correlationId, cancellationToken);
        }
    }
}
