// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.EventStore;

using Chaos.Mongo.EventStore.Errors;
using MongoDB.Driver;

/// <summary>
/// Appends events to several event streams in one transaction. The streams may belong to the same event store or to
/// different ones registered in the same container.
/// </summary>
/// <remarks>
///     <para>
///     Use it when aggregates must never disagree. When a later update is acceptable, append to one stream and let an
///     outbox message trigger the change of the other aggregate instead.
///     </para>
///     <para>
///     The appender writes with the options of each registered event store, but does not call
///     <see cref="IEventStore{TAggregate}"/>. Decorators of that interface do not apply to multi-stream appends.
///     </para>
/// </remarks>
public interface IMultiEventStreamAppender
{
    /// <summary>
    /// Appends the events of all streams in the batch, or of none.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///     Each stream follows the rules of <see cref="IEventStore{TAggregate}.AppendEventsAsync"/>, including
    ///     observational events, checkpoints, integrity protection and the bulk-write optimization of its store. Each
    ///     stream chooses between store-assigned and explicit versions.
    ///     </para>
    ///     <para>
    ///     When all versions in the batch are store-assigned, a concurrent commit to one stream, or a rebuild of its
    ///     read model with <see cref="IDerivedDataRebuilder{TAggregate}"/>, makes the append reload all streams, check
    ///     their expected revisions, execute all events again and retry. The number of retries is the lowest
    ///     <see cref="MongoEventStoreOptions{TAggregate}.MaxAppendRetries"/> of the participating stores. When they are
    ///     exhausted, the append throws <see cref="MongoConcurrencyException"/>. When any stream uses explicit
    ///     versions, a conflict ends the append immediately. A stream that changes while its earlier events are sealed
    ///     for integrity protection also ends the append without a retry.
    ///     </para>
    ///     <para>
    ///     <see cref="Event{TAggregate}.Execute"/> and <paramref name="onBeforeCommit"/> may run more than once and must be
    ///     deterministic. If the append throws, store-assigned versions are reset to <c>0</c> on the events of all
    ///     streams that use them.
    ///     </para>
    ///     <para>
    ///     To require that an aggregate the operation does not change stays unchanged, add an
    ///     <see cref="ObservationalEvent{TAggregate}"/> for it with an expected revision. Do not guard heavily shared
    ///     aggregates this way: batches that guard the same aggregate compete for its next position and can exhaust
    ///     their retries.
    ///     </para>
    ///     <para>
    ///     The hash chains of protected streams do not link the streams of a batch. To record that their events belong
    ///     together, give the events a shared operation ID as a regular property.
    ///     </para>
    ///     <para>
    ///     A <see cref="MongoEventStoreException"/> caused by a stream names it in
    ///     <see cref="MongoEventStoreException.AggregateType"/> and <see cref="MongoEventStoreException.AggregateId"/>.
    ///     Exceptions from <paramref name="onBeforeCommit"/> and other exceptions from
    ///     <see cref="Event{TAggregate}.Execute"/> propagate unchanged.
    ///     </para>
    ///     <para>
    ///     When the driver cannot confirm the commit, its error leaves the outcome unknown: the batch was committed
    ///     completely or not at all. Before treating a retry or a <see cref="MongoDuplicateEventException"/> as success,
    ///     confirm by the event IDs that the original operation was committed.
    ///     </para>
    /// </remarks>
    /// <param name="batch">The streams and their events. Each stream may be added only once.</param>
    /// <param name="onBeforeCommit">
    /// An optional callback invoked within the transaction after the writes of all streams. Receives the session handle,
    /// the aggregates with the events applied, and an <see cref="IMongoHelper"/> for additional transactional operations.
    /// Use the supplied session for writes, leave the commit to the appender, make the callback safe to repeat, treat the
    /// aggregates as read-only and throw to signal failure. A nested append through
    /// <see cref="IEventStore{TAggregate}"/> or this interface opens its own transaction and is not part of this one.
    /// </param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>
    /// The in-memory aggregates with all events applied. If <paramref name="onBeforeCommit"/> aborts the transaction
    /// and returns normally, the append still returns the aggregates although nothing was persisted. Store-assigned
    /// versions stay set on the events in this case. Appending the same instances again therefore uses explicit
    /// versions, which disables the retries for the whole batch.
    /// </returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="batch"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">
    /// Thrown before any database access when <paramref name="batch"/> is empty, contains a stream more than once, or
    /// contains events that <see cref="IEventStore{TAggregate}.AppendEventsAsync"/> rejects without reading the stream.
    /// Also thrown when explicit versions leave a gap above a stream's highest version.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// Thrown before any database access when no event store is registered for an aggregate type in the batch. Also
    /// thrown when a participating store enables the bulk-write optimization and the MongoDB <c>buildInfo</c> response
    /// contains no usable server version.
    /// </exception>
    /// <exception cref="MongoEventValidationException">
    /// Thrown when an event cannot be applied because the aggregate's state does not permit it, and when an
    /// observational event has no preceding state-changing event.
    /// </exception>
    /// <exception cref="MongoConcurrencyException">
    /// Thrown when an expected revision does not match, when an explicit version was already committed, when a stream
    /// changes concurrently during pre-append integrity sealing, and when a concurrent commit or rebuild causes a
    /// conflict in a batch with explicit versions or after the retries are exhausted.
    /// </exception>
    /// <exception cref="MongoDuplicateEventException">
    /// Thrown when an event with the same ID already exists in its store, or repeats within the batch in one store.
    /// Never retried.
    /// </exception>
    /// <exception cref="MongoConcurrencyIndexMissingException">
    /// Thrown when the unique concurrency index of a participating store can be neither verified nor created. It names
    /// only the aggregate type.
    /// </exception>
    /// <exception cref="MongoEventStoreException">
    /// Thrown when a stream contains events but its read model is missing, or when its integrity chain cannot be
    /// continued.
    /// </exception>
    /// <exception cref="NotSupportedException">
    /// Thrown when a participating store enables the bulk-write optimization and the MongoDB server is older than 8.0.
    /// </exception>
    Task<MultiEventStreamAppendResult> AppendAsync(
        MultiEventStreamAppendBatch batch,
        Func<IClientSessionHandle, MultiEventStreamAppendResult, IMongoHelper, CancellationToken, Task>? onBeforeCommit = null,
        CancellationToken cancellationToken = default);
}
