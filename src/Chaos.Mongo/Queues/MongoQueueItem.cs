// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.Queues;

using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

/// <summary>
/// Representation of a MongoDB queue item.
/// </summary>
[BsonIgnoreExtraElements]
public class MongoQueueItem
{
    /// <summary>
    /// Initializes a new instance of the <see cref="MongoQueueItem"/> class.
    /// </summary>
    internal MongoQueueItem() { }

    /// <summary>
    /// Gets the number of times this item has been acquired/claimed for processing, not the number of failures. Every
    /// lock acquisition increments this, including a lease-expiry reclaim after a crash, so an item that
    /// succeeds on its very first acquisition has <c>AttemptCount == 1</c>. Requeueing a dead-lettered item resets the
    /// count to <c>0</c>.
    /// </summary>
    public Int64 AttemptCount { get; internal set; }

    /// <summary>
    /// Gets the UTC timestamp when the queue item was closed.
    /// </summary>
    [BsonIgnoreIfNull]
    public DateTime? ClosedUtc { get; internal set; }

    /// <summary>
    /// Gets the UTC timestamp when the queue item was created.
    /// </summary>
    public required DateTime CreatedUtc { get; init; }

    /// <summary>
    /// Gets the UTC timestamp when a resolved failure (a thrown handler exception, a DI resolution failure, or a poison-payload
    /// read failure) deferred this item's retry, left locked until its lease naturally expires. Not set when a configured
    /// backoff unlocked the item and stored <see cref="NextAttemptUtc"/> instead. Distinguishes an
    /// ordinary, already-logged retry from a lock actually abandoned by a crash: only the latter should record
    /// <c>chaos.mongo.queue.lock.recovered</c> on its next reacquisition. Cleared whenever the next acquisition is
    /// granted, so a missing value (including on documents written before this property existed) behaves like a
    /// lock that was never deliberately deferred.
    /// </summary>
    [BsonIgnoreIfNull]
    public DateTime? DeferredUtc { get; internal set; }

    /// <summary>
    /// Gets the message of the last handled failure (a thrown handler exception, a DI resolution failure, or a
    /// payload read failure), or <c>null</c> if none was stored.
    /// </summary>
    /// <remarks>
    /// The message describes the last failure, not the current state: it stays on an item that succeeds after a retry.
    /// It is <c>null</c> when every attempt was abandoned, for example by a crash, and on items last processed by a
    /// version that did not store it. Requeueing a dead-lettered item clears it.
    /// </remarks>
    [BsonIgnoreIfNull]
    public String? Error { get; internal set; }

    /// <summary>
    /// Gets the unique identifier of the queue item.
    /// </summary>
    public required ObjectId Id { get; init; }

    /// <summary>
    /// Gets a value indicating whether the queue item is closed.
    /// </summary>
    public Boolean IsClosed { get; internal set; }

    /// <summary>
    /// Gets a value indicating whether the queue item is locked.
    /// </summary>
    /// <remarks>
    /// Locking is used to guarantee exclusive access.
    /// </remarks>
    public Boolean IsLocked { get; internal set; }

    /// <summary>
    /// Gets a value indicating whether the queue item exhausted its retry policy and is now terminal. Reached either
    /// when the last attempt <see cref="MongoQueueDefinition.MaxRetries"/> allows is resolved by a handler failure, a
    /// deserialization failure, or a DI failure, or when a lease-expiry reclaim finds that the existing
    /// <see cref="AttemptCount"/> already exceeds <see cref="MongoQueueDefinition.MaxRetries"/> — in which case
    /// the reclaim transitions the item directly to terminal without granting it a further lock.
    /// </summary>
    public Boolean IsTerminal { get; internal set; }

    /// <summary>
    /// Gets the UTC timestamp when the queue item was locked.
    /// </summary>
    [BsonIgnoreIfNull]
    public DateTime? LockedUtc { get; internal set; }

    /// <summary>
    /// Gets the UTC timestamp before which an unlocked item is not retried, or <c>null</c> if no retry is scheduled.
    /// </summary>
    /// <remarks>
    /// Set when an attempt failed and the queue has a backoff, see
    /// <see cref="MongoQueueBuilder{TPayload}.WithRetryBackoff"/>. The next acquisition clears it, and so does requeueing a
    /// dead-lettered item. It has no effect on a locked item, which only becomes available when its lease expires.
    /// </remarks>
    [BsonIgnoreIfNull]
    public DateTime? NextAttemptUtc { get; internal set; }

    /// <summary>
    /// Creates a dead-lettered queue item as <see cref="IMongoQueueDeadLetters"/> returns it, for tests of code that uses
    /// that service.
    /// </summary>
    /// <remarks>
    /// The library creates the items it stores itself. The created item is terminal: <see cref="IsClosed"/> and
    /// <see cref="IsTerminal"/> are <c>true</c>, and it holds no lock.
    /// </remarks>
    /// <typeparam name="TPayload">The type of payload stored in the queue item.</typeparam>
    /// <param name="payload">The payload.</param>
    /// <param name="id">The identifier of the item. Defaults to a newly generated identifier.</param>
    /// <param name="createdUtc">The UTC time the item was created. Defaults to the current time.</param>
    /// <param name="attemptCount">The number of times the item was acquired for processing. Defaults to <c>1</c>.</param>
    /// <param name="error">The message of the last handled failure. Defaults to none.</param>
    /// <param name="closedUtc">The UTC time the item became terminal. Defaults to the current time.</param>
    /// <returns>The dead-lettered queue item.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="payload"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">
    /// The <see cref="DateTime.Kind"/> of <paramref name="createdUtc"/> or <paramref name="closedUtc"/> is not
    /// <see cref="DateTimeKind.Utc"/>.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="attemptCount"/> is less than <c>1</c>.</exception>
    public static MongoQueueItem<TPayload> CreateTerminal<TPayload>(TPayload payload,
                                                                    ObjectId? id = null,
                                                                    DateTime? createdUtc = null,
                                                                    Int64 attemptCount = 1,
                                                                    String? error = null,
                                                                    DateTime? closedUtc = null)
        where TPayload : class
    {
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentOutOfRangeException.ThrowIfLessThan(attemptCount, 1);
        if (createdUtc is { Kind: not DateTimeKind.Utc })
        {
            throw new ArgumentException("The creation time must be a UTC time.", nameof(createdUtc));
        }

        if (closedUtc is { Kind: not DateTimeKind.Utc })
        {
            throw new ArgumentException("The closing time must be a UTC time.", nameof(closedUtc));
        }

        var now = DateTime.UtcNow;
        return new MongoQueueItem<TPayload>
        {
            AttemptCount = attemptCount,
            ClosedUtc = closedUtc ?? now,
            CreatedUtc = createdUtc ?? now,
            Error = error,
            Id = id ?? ObjectId.GenerateNewId(),
            IsClosed = true,
            IsTerminal = true,
            Payload = payload
        };
    }
}

/// <summary>
/// Representation of a MongoDB queue item with strongly-typed payload.
/// </summary>
/// <typeparam name="TPayload">The type of payload stored in the queue item.</typeparam>
[BsonIgnoreExtraElements]
public sealed class MongoQueueItem<TPayload> : MongoQueueItem
    where TPayload : class
{
    /// <summary>
    /// Gets the strongly-typed payload of the queue item.
    /// </summary>
    public required TPayload Payload { get; init; }

    /// <summary>
    /// Gets the full type name of <typeparamref name="TPayload"/>, stored alongside the payload for deserialization.
    /// </summary>
    public String PayloadType { get; init; } = typeof(TPayload).FullName ??
                                               throw new InvalidOperationException(
                                                   $"Type {typeof(TPayload)} does not have a FullName, which is required for payload deserialization.");
}
