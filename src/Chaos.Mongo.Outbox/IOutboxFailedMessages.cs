// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.Outbox;

using MongoDB.Bson;

/// <summary>
/// Lists, counts, requeues and deletes the failed messages of an outbox: the messages that exhausted their retry budget
/// and are in the state <see cref="OutboxMessageState.Failed"/>.
/// </summary>
/// <remarks>
///     <para>
///     The service works on the outbox's collection and does not need a running processor. It creates no indexes: the index
///     that serves <see cref="ListAsync"/> and <see cref="CountAsync"/> is one of the managed indexes that the outbox
///     configurator creates.
///     </para>
///     <para>
///     The service covers every failed message of the outbox, whether or not the processing filter of this application
///     selects it. Every requeue and delete applies only to messages that are failed at the moment of the write. A message
///     that was requeued and exhausted its retry budget again is failed again under the same identifier.
///     </para>
/// </remarks>
public interface IOutboxFailedMessages
{
    /// <summary>
    /// Counts the failed messages.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The number of failed messages.</returns>
    Task<Int64> CountAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes every message that is failed when the operation reaches it, including messages that no earlier
    /// <see cref="ListAsync"/> call returned.
    /// </summary>
    /// <remarks>
    /// Each message is deleted atomically, the operation as a whole is not atomic. It can be repeated after an
    /// interruption.
    /// </remarks>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The number of deleted messages.</returns>
    /// <exception cref="InvalidOperationException">The outbox's collection uses an unacknowledged write concern.</exception>
    Task<Int64> DeleteAllAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes a message if it is failed.
    /// </summary>
    /// <param name="id">The identifier of the message.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// <c>true</c> if the message was deleted; <c>false</c> if nothing changed because the message does not exist or is not
    /// failed.
    /// </returns>
    /// <exception cref="InvalidOperationException">The outbox's collection uses an unacknowledged write concern.</exception>
    Task<Boolean> DeleteAsync(ObjectId id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists one page of the failed messages with their payloads, ordered by identifier.
    /// </summary>
    /// <remarks>
    /// To read the next page, pass the identifier of the last returned message as <paramref name="afterId"/>. A message
    /// that fails while pages are read is missing from the listing if its identifier precedes <paramref name="afterId"/>.
    /// </remarks>
    /// <param name="afterId">The identifier after which the page starts, or <c>null</c> for the first page.</param>
    /// <param name="limit">The maximum number of messages to return.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The messages of the page. Fewer than <paramref name="limit"/> messages mean that there are no more pages.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="limit"/> is less than <c>1</c>.</exception>
    Task<IReadOnlyList<OutboxMessage>> ListAsync(ObjectId? afterId = null, Int32 limit = 100, CancellationToken cancellationToken = default);

    /// <summary>
    /// Requeues every message that is failed when the operation reaches it, including messages that no earlier
    /// <see cref="ListAsync"/> call returned. See <see cref="RequeueAsync"/> for the effect on a message.
    /// </summary>
    /// <remarks>
    /// Each message is requeued atomically, the operation as a whole is not atomic. It can be repeated after an
    /// interruption.
    /// </remarks>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The number of requeued messages.</returns>
    /// <exception cref="InvalidOperationException">The outbox's collection uses an unacknowledged write concern.</exception>
    Task<Int64> RequeueAllAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Requeues a message if it is failed, so that a running processor publishes it again.
    /// </summary>
    /// <remarks>
    /// The message is <see cref="OutboxMessageState.Pending"/> and eligible immediately, with its full retry budget:
    /// <see cref="OutboxMessage.AttemptCount"/> starts at <c>0</c> again, and <see cref="OutboxMessage.Error"/> is cleared.
    /// <see cref="OutboxMessage.Id"/> and <see cref="OutboxMessage.CreatedUtc"/> stay unchanged. A processor whose
    /// processing filter does not select the message leaves it pending.
    /// </remarks>
    /// <param name="id">The identifier of the message.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// <c>true</c> if the message was requeued; <c>false</c> if nothing changed because the message does not exist or is not
    /// failed.
    /// </returns>
    /// <exception cref="InvalidOperationException">The outbox's collection uses an unacknowledged write concern.</exception>
    Task<Boolean> RequeueAsync(ObjectId id, CancellationToken cancellationToken = default);
}
