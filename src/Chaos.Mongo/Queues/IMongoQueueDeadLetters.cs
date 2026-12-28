// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.Queues;

using MongoDB.Bson;

/// <summary>
/// Lists, counts, requeues and deletes the dead-lettered items of a queue: the items that exhausted their retry budget
/// and are terminal (<see cref="MongoQueueItem.IsTerminal"/>).
/// </summary>
/// <remarks>
///     <para>
///     The service works on the queue's collection and does not need a running subscription. It creates no indexes: the
///     processing index that serves <see cref="ListAsync"/> and <see cref="CountAsync"/> is created when a subscription of
///     the queue starts.
///     </para>
///     <para>
///     Every requeue and delete applies only to items that are dead-lettered at the moment of the write. An item that was
///     requeued and exhausted its retry budget again is dead-lettered again under the same identifier.
///     </para>
/// </remarks>
public interface IMongoQueueDeadLetters
{
    /// <summary>
    /// Gets the configuration of the queue whose dead-lettered items this service manages.
    /// </summary>
    MongoQueueDefinition QueueDefinition { get; }

    /// <summary>
    /// Counts the dead-lettered items.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The number of dead-lettered items.</returns>
    Task<Int64> CountAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes every item that is dead-lettered when the operation reaches it, including items that no earlier
    /// <see cref="ListAsync"/> call returned.
    /// </summary>
    /// <remarks>
    /// Each item is deleted atomically, the operation as a whole is not atomic. It can be repeated after an interruption.
    /// </remarks>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The number of deleted items.</returns>
    /// <exception cref="InvalidOperationException">The queue's collection uses an unacknowledged write concern.</exception>
    Task<Int64> DeleteAllAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes an item if it is dead-lettered.
    /// </summary>
    /// <param name="id">The identifier of the item.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// <c>true</c> if the item was deleted; <c>false</c> if nothing changed because the item does not exist or is not
    /// dead-lettered.
    /// </returns>
    /// <exception cref="InvalidOperationException">The queue's collection uses an unacknowledged write concern.</exception>
    Task<Boolean> DeleteAsync(ObjectId id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists one page of the dead-lettered items, ordered by identifier.
    /// </summary>
    /// <remarks>
    /// The payload is neither read nor transferred, so items whose payload cannot be deserialized are listed too. Read a
    /// payload with <see cref="IMongoQueueDeadLetters{TPayload}.GetAsync"/>. To read the next page, pass the identifier of
    /// the last returned item as <paramref name="afterId"/>. An item that becomes dead-lettered while pages are read is
    /// missing from the listing if its identifier precedes <paramref name="afterId"/>.
    /// </remarks>
    /// <param name="afterId">The identifier after which the page starts, or <c>null</c> for the first page.</param>
    /// <param name="limit">The maximum number of items to return.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The items of the page. Fewer than <paramref name="limit"/> items mean that there are no more pages.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="limit"/> is less than <c>1</c>.</exception>
    Task<IReadOnlyList<MongoQueueItem>> ListAsync(ObjectId? afterId = null, Int32 limit = 100, CancellationToken cancellationToken = default);

    /// <summary>
    /// Requeues every item that is dead-lettered when the operation reaches it, including items that no earlier
    /// <see cref="ListAsync"/> call returned. See <see cref="RequeueAsync"/> for the effect on an item.
    /// </summary>
    /// <remarks>
    /// Each item is requeued atomically, the operation as a whole is not atomic. It can be repeated after an interruption.
    /// </remarks>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The number of requeued items.</returns>
    /// <exception cref="InvalidOperationException">The queue's collection uses an unacknowledged write concern.</exception>
    Task<Int64> RequeueAllAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Requeues an item if it is dead-lettered, so that a running subscription processes it again.
    /// </summary>
    /// <remarks>
    /// The item gets its full retry budget: <see cref="MongoQueueItem.AttemptCount"/> starts at <c>0</c> again, and
    /// <see cref="MongoQueueItem.Error"/> is cleared. <see cref="MongoQueueItem.Id"/> and
    /// <see cref="MongoQueueItem.CreatedUtc"/> stay unchanged.
    /// </remarks>
    /// <param name="id">The identifier of the item.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// <c>true</c> if the item was requeued; <c>false</c> if nothing changed because the item does not exist or is not
    /// dead-lettered.
    /// </returns>
    /// <exception cref="InvalidOperationException">The queue's collection uses an unacknowledged write concern.</exception>
    Task<Boolean> RequeueAsync(ObjectId id, CancellationToken cancellationToken = default);
}

/// <summary>
/// Lists, counts, requeues and deletes the dead-lettered items of the queue for <typeparamref name="TPayload"/>, and reads
/// their payloads.
/// </summary>
/// <typeparam name="TPayload">The type of payload stored in the queue.</typeparam>
public interface IMongoQueueDeadLetters<TPayload> : IMongoQueueDeadLetters
    where TPayload : class
{
    /// <summary>
    /// Reads a dead-lettered item with its payload.
    /// </summary>
    /// <remarks>
    /// When the stored payload cannot be deserialized, the exception of the MongoDB driver propagates. Such an item can
    /// still be listed, requeued and deleted.
    /// </remarks>
    /// <param name="id">The identifier of the item.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The item, or <c>null</c> if it does not exist or is not dead-lettered.</returns>
    Task<MongoQueueItem<TPayload>?> GetAsync(ObjectId id, CancellationToken cancellationToken = default);
}
