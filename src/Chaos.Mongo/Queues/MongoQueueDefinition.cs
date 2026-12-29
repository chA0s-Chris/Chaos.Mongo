// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.Queues;

/// <summary>
/// Definition of a MongoDB queue.
/// </summary>
public sealed record MongoQueueDefinition
{
    /// <summary>
    /// Gets a value indicating whether to automatically start the subscription.
    /// </summary>
    public required Boolean AutoStartSubscription { get; init; }

    /// <summary>
    /// Gets the number of queue payloads that will be processed sequentially before
    /// the remaining payloads are sorted again.
    /// </summary>
    public required Int32 BatchSize { get; init; }

    /// <summary>
    /// Gets the name of the collection.
    /// </summary>
    public required String CollectionName { get; init; }

    /// <summary>
    /// Gets the duration that a queue item lock remains valid before another consumer may recover it.
    /// </summary>
    public required TimeSpan LockLeaseTime { get; init; }

    /// <summary>
    /// Gets the number of retries allowed after the first delivery attempt, so a configured value of <c>N</c> allows
    /// <c>N + 1</c> total delivery attempts before a queue item becomes terminal. Every lock acquisition counts
    /// as a delivery attempt, not only a thrown handler exception. <c>null</c> means failed items keep retrying,
    /// after the delay of the configured backoff (see <see cref="RetryBackoffInitialDelay"/>) or, without one, after
    /// lease expiry. This is the same meaning as the transactional outbox's <c>OutboxBuilder.WithMaxRetries</c>.
    /// </summary>
    public Int32? MaxRetries { get; init; } = MongoDefaults.QueueMaxRetries;

    /// <summary>
    /// Gets the type of the payload.
    /// </summary>
    public required Type PayloadType { get; init; }

    /// <summary>
    /// Gets the duration that successfully processed queue items are retained before TTL cleanup removes them.
    /// <c>null</c> means successful items are deleted immediately after processing.
    /// Terminal failed items stay queryable for dead-letter handling.
    /// </summary>
    public TimeSpan? RetentionPeriod { get; init; } = MongoDefaults.QueueRetentionPeriod;

    /// <summary>
    /// Gets the delay before the first retry of a failed item. It doubles with every further attempt, up to
    /// <see cref="RetryBackoffMaxDelay"/>. <c>null</c> means that no backoff is configured, and that failed items are
    /// retried after their lock lease expires.
    /// </summary>
    public TimeSpan? RetryBackoffInitialDelay { get; init; }

    /// <summary>
    /// Gets the maximum delay before a retry of a failed item. <c>null</c> means that no backoff is configured, and that
    /// failed items are retried after their lock lease expires.
    /// </summary>
    public TimeSpan? RetryBackoffMaxDelay { get; init; }
}
