// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.EventStore;

using Chaos.Mongo.EventStore.Errors;
using MongoDB.Driver;

/// <summary>
/// Provides event sourcing operations for a specific aggregate type.
/// </summary>
/// <typeparam name="TAggregate">The aggregate type.</typeparam>
public interface IEventStore<TAggregate> where TAggregate : class, IAggregate, new()
{
    /// <summary>
    /// Appends events to the event store within a transaction.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///     All events must target the same aggregate (same <see cref="Event{TAggregate}.AggregateId"/>).
    ///     Their versions are either all left unset (<c>0</c>) or all set explicitly.
    ///     </para>
    ///     <para>
    ///     Store-assigned versions: when every version is <c>0</c>, the event store assigns sequential versions after
    ///     the stream's highest version and writes them back to the events. If another writer commits to the stream
    ///     concurrently, or a rebuild replaces the read model, the append reloads the stream and the read model,
    ///     re-checks <paramref name="expectedRevision"/>, executes the events again against the fresh aggregate and
    ///     retries, up to <see cref="MongoEventStoreOptions{TAggregate}.MaxAppendRetries"/> additional times.
    ///     <see cref="Event{TAggregate}.Execute"/> and <paramref name="onBeforeCommit"/> may therefore run more than
    ///     once and must be deterministic. If the append throws, the store-assigned versions are reset to <c>0</c>.
    ///     </para>
    ///     <para>
    ///     Explicit versions: the events must have sequential versions starting from the stream's highest
    ///     version + 1. The highest version is read from the events collection, so it includes observational
    ///     events. An optimistic-concurrency conflict ends an explicit-version append immediately.
    ///     </para>
    ///     <para>
    ///     A first event whose version was already committed is treated as an optimistic-concurrency
    ///     conflict rather than invalid input, because another writer may have committed that version
    ///     after the caller read the stream. Resubmitting an event that is already stored is an
    ///     idempotent retry and reports <see cref="MongoDuplicateEventException"/> instead. A version
    ///     above the stream's highest version + 1 remains invalid caller input.
    ///     </para>
    ///     <para>
    ///     Events are first applied to the aggregate in memory to validate that the aggregate's
    ///     current state permits the operations. If validation succeeds, the events are persisted
    ///     within a transaction along with the updated read model and optional checkpoint.
    ///     </para>
    ///     <para>
    ///     Each event's <see cref="Event{TAggregate}.Revision"/> is set by the event store. A state-changing
    ///     event increments the aggregate's <see cref="IAggregate.Revision"/> and sets its
    ///     <see cref="IAggregate.Version"/> to the event's position. An <see cref="ObservationalEvent{TAggregate}"/>
    ///     records the revision it observed and changes neither; a batch of only observational events
    ///     writes neither the read model nor a checkpoint. An observational event requires a preceding
    ///     state-changing event in the stream or earlier in the same batch.
    ///     </para>
    ///     <para>
    ///     If an event's <see cref="Event{TAggregate}.Execute"/> method throws (e.g., because the
    ///     aggregate is in an invalid state), no events are persisted.
    ///     </para>
    ///     <para>
    ///     If <paramref name="onBeforeCommit"/> is provided, it is invoked within the transaction
    ///     after all event store operations complete but before the transaction commits. This allows
    ///     additional transactional operations (e.g., inserting into a transactional outbox).
    ///     In either version mode, the driver can invoke the callback again when it retries the transaction after
    ///     a transient error.
    ///     Throw an exception from the callback to signal a failed append.
    ///     </para>
    ///     <para>
    ///     Changes made to the returned object after the append affect only that in-memory object.
    ///     </para>
    ///     <para>
    ///     A <see cref="MongoEventStoreException"/> caused by the stream names it in
    ///     <see cref="MongoEventStoreException.AggregateType"/> and <see cref="MongoEventStoreException.AggregateId"/>.
    ///     A <see cref="MongoConcurrencyIndexMissingException"/> names only the type. Exceptions from
    ///     <paramref name="onBeforeCommit"/> propagate unchanged.
    ///     To append to several streams in one transaction, use <see cref="IMultiEventStreamAppender"/>. A nested append
    ///     in <paramref name="onBeforeCommit"/> opens its own transaction and is not atomic with this one.
    ///     </para>
    /// </remarks>
    /// <param name="events">
    /// The events to append. Must all target the same aggregate, with either unset or sequential versions.
    /// </param>
    /// <param name="expectedRevision">
    /// The aggregate revision the caller prepared the events against, or <c>null</c> to skip the check. When
    /// supplied and different from the aggregate's current revision, the append fails before anything is executed
    /// or persisted. Observational events appended concurrently do not change the revision, and neither does a rebuild
    /// of the read model with <see cref="IDerivedDataRebuilder{TAggregate}"/>.
    /// </param>
    /// <param name="onBeforeCommit">
    /// An optional callback invoked within the transaction before commit. Receives the session handle, the aggregate
    /// with the events applied, and an <see cref="IMongoHelper"/> for additional transactional operations.
    /// </param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>
    /// The in-memory aggregate with all events applied. If <paramref name="onBeforeCommit"/> aborts the transaction
    /// and returns normally, the append still returns the aggregate and the transaction's writes are rolled back.
    /// Store-assigned versions stay set on the supplied events in this case, so a subsequent append reusing those
    /// instances uses explicit versions.
    /// </returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="events"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">
    /// Thrown when <paramref name="events"/> is empty, contains <c>null</c>, contains events for different aggregates,
    /// mixes unset and explicit versions, starts at a version below one, leaves a gap above the stream's
    /// highest version, or continues with non-sequential versions. Also thrown for a
    /// <see cref="Integrity.PersonalDataErased{TAggregate}"/> event, which only the personal data eraser appends,
    /// and for any other event whose runtime type was not registered with
    /// <see cref="MongoEventStoreBuilder{TAggregate}.WithEvent{TEvent}(String?)"/>.
    /// </exception>
    /// <exception cref="MongoEventValidationException">
    /// Thrown when an event cannot be applied because the aggregate's state does not permit it, and when
    /// an observational event has no preceding state-changing event.
    /// </exception>
    /// <exception cref="MongoConcurrencyException">
    /// Thrown when <paramref name="expectedRevision"/> does not match the aggregate's revision, when the first explicit
    /// event version is stale and none of the supplied event IDs are stored, or when the stream changes concurrently
    /// during pre-append integrity sealing. A concurrent state change between reading the stream and the read model, a
    /// read model that was rebuilt or removed after it was loaded, or a duplicate-key write error on the
    /// <c>AggregateId_with_Version_Unique</c> index, raises this exception immediately for explicit versions or after
    /// <see cref="MongoEventStoreOptions{TAggregate}.MaxAppendRetries"/> is exhausted for store-assigned versions.
    /// </exception>
    /// <exception cref="MongoDuplicateEventException">
    /// Thrown when an event with the same ID already exists. Never retried.
    /// </exception>
    /// <exception cref="MongoConcurrencyIndexMissingException">
    /// Thrown when concurrency index verification is enabled and MongoDB rejects the request for the unique
    /// <c>(AggregateId, Version)</c> index because the connection lacks <c>createIndex</c> permission or the server
    /// reports <c>IndexOptionsConflict</c> or <c>IndexKeySpecsConflict</c>. An equivalent index under another name
    /// can cause a conflict.
    /// </exception>
    /// <exception cref="MongoEventStoreException">
    /// Thrown when the stream contains events but the aggregate's read model is missing, which
    /// <see cref="IDerivedDataRebuilder{TAggregate}"/> repairs, or when the integrity chain cannot be continued, for
    /// example because a predecessor is missing, stored integrity data is malformed, or the unsealed prefix exceeds one
    /// sealing chunk.
    /// </exception>
    /// <exception cref="NotSupportedException">
    /// Thrown when bulk-write optimization is enabled and the MongoDB server is older than 8.0.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// Thrown when bulk-write optimization is enabled and the MongoDB <c>buildInfo</c> response contains no usable
    /// server version.
    /// </exception>
    Task<TAggregate> AppendEventsAsync(
        IEnumerable<Event<TAggregate>> events,
        Int64? expectedRevision = null,
        Func<IClientSessionHandle, TAggregate, IMongoHelper, CancellationToken, Task>? onBeforeCommit = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the event stream for an aggregate, ordered by version.
    /// </summary>
    /// <remarks>
    /// The stream includes observational events. Events stored before revisions existed are returned with
    /// <see cref="Event{TAggregate}.Revision"/> equal to their version.
    /// </remarks>
    /// <param name="aggregateId">The aggregate identifier.</param>
    /// <param name="fromVersion">The minimum version (inclusive). Defaults to 0 (all events).</param>
    /// <param name="toVersion">The maximum version (inclusive). Defaults to null (no upper bound).</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>An async enumerable of events ordered by version.</returns>
    IAsyncEnumerable<Event<TAggregate>> GetEventStreamAsync(
        Guid aggregateId,
        Int64 fromVersion = 0,
        Int64? toVersion = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets the expected next version for the specified aggregate.
    /// </summary>
    /// <remarks>
    /// Returns the highest existing version + 1, or 1 if no events exist for this aggregate.
    /// This returns the expected next version based on current state, not a reserved slot.
    /// Concurrent callers may receive the same value; only the first to insert will succeed
    /// (enforced by the unique compound index on <c>(AggregateId, Version)</c>).
    /// </remarks>
    /// <param name="aggregateId">The aggregate identifier.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The expected next version number.</returns>
    Task<Int64> GetExpectedNextVersionAsync(Guid aggregateId, CancellationToken cancellationToken = default);
}
