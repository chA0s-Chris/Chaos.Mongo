// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.Queues;

using MongoDB.Bson;

/// <summary>
/// Describes the queue item, and the attempt to process it, that an
/// <see cref="IMongoQueueContextPayloadHandler{TPayload}"/> is called for.
/// </summary>
/// <remarks>
/// The subscription creates the context for every call. The setters are public so that tests can build instances.
/// </remarks>
public sealed class MongoQueueItemContext
{
    /// <summary>
    /// Gets the number of this attempt, starting at <c>1</c>.
    /// </summary>
    /// <remarks>
    /// Every granted lock acquisition counts as an attempt, whether or not it reached a handler, so a handler may never
    /// see attempt <c>1</c>. Requeueing a dead-lettered item restarts the number at <c>1</c> under the same
    /// <see cref="ItemId"/>.
    /// </remarks>
    public required Int64 AttemptNumber { get; init; }

    /// <summary>
    /// Gets the UTC timestamp when the queue item was created.
    /// </summary>
    public required DateTime CreatedUtc { get; init; }

    /// <summary>
    /// Gets a value indicating whether this attempt is the last one that the retry budget of the subscription
    /// processing the item allows. Always <c>false</c> with unlimited retries.
    /// </summary>
    /// <remarks>
    /// The value reflects only the budget configured on the processing subscription. The item can still be attempted
    /// again, for example when an instance with a larger budget takes it over or when it is requeued. A handler may
    /// also never see <c>true</c>, because the last attempt can be used up before the handler runs.
    /// </remarks>
    public required Boolean IsLastAttempt { get; init; }

    /// <summary>
    /// Gets the unique identifier of the queue item. It stays the same across all attempts and when a dead-lettered
    /// item is requeued.
    /// </summary>
    /// <remarks>
    /// It identifies the queue item, not a business operation: publishing the same payload twice creates two items with
    /// different identifiers.
    /// </remarks>
    public required ObjectId ItemId { get; init; }
}
