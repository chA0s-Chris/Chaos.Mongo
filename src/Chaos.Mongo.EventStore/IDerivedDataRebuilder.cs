// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.EventStore;

using Chaos.Mongo.EventStore.Errors;

/// <summary>
/// Rebuilds the derived data of an event store, its read models and existing checkpoints, from the events. Use it after
/// a change to <see cref="Event{TAggregate}.Execute"/>, or when a read model is missing or wrong. Registered for every
/// event store.
/// </summary>
/// <remarks>
/// A rebuild is a maintenance operation. Run it only after every application instance uses the new
/// <see cref="Event{TAggregate}.Execute"/> code, because older instances keep writing the old state. For a protected
/// store, verify the stream first: a difference between events and derived data can be a sign of tampering, and the
/// rebuild replaces the differing data without checking the chain.
/// </remarks>
/// <typeparam name="TAggregate">The aggregate type.</typeparam>
public interface IDerivedDataRebuilder<TAggregate> where TAggregate : class, IAggregate, new()
{
    /// <summary>
    /// Replays all events of a stream and replaces its read model and the state of its existing checkpoints in one
    /// transaction. Neither of them has to exist or to be readable. Events are never changed.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///     The rebuild can run while events are appended. An append that loaded the read model before the rebuild
    ///     committed and would replace it afterwards is rolled back. It is retried when all versions of its batch are
    ///     assigned by the event store, and otherwise throws <see cref="MongoConcurrencyException"/>. The revision does
    ///     not change, so an <c>expectedRevision</c> does not detect a rebuild.
    ///     </para>
    ///     <para>
    ///     The replay starts with the <see cref="IAggregate.CreatedUtc"/> of the stored read model. If it cannot be
    ///     read, the value of the earliest checkpoint with a readable one is used, and then that of the first event. Read
    ///     model fields written outside <see cref="Event{TAggregate}.Execute"/> are reset. Checkpoints that do not exist
    ///     are not created.
    ///     </para>
    ///     <para>
    ///     The replay must finish within the server's transaction lifetime, 60 seconds by default. The driver repeats a
    ///     rebuild that exceeds it or conflicts with an append, for up to about two minutes. If the outcome of the
    ///     commit stays unknown, for example after a lost connection, the rebuild can be repeated.
    ///     </para>
    /// </remarks>
    /// <param name="aggregateId">The aggregate identifier.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>
    /// The rebuilt aggregate, or <c>null</c> when it has no events, no read model and no checkpoints.
    /// </returns>
    /// <exception cref="InvalidOperationException">
    /// Thrown when the mapping of the aggregate does not ignore unknown elements, collects them in an extra-elements
    /// member, stores a member as <c>_rebuildId</c>, or is a custom serializer. A rebuilt read model carries this
    /// additional element until the next append that changes the aggregate.
    /// </exception>
    /// <exception cref="MongoEventStoreException">
    /// Thrown when events are missing, for example because the stored read model is ahead of them, or when a checkpoint
    /// has no state-changing event at its version. A read model or checkpoint that is itself wrong must be deleted
    /// before the rebuild. Errors of this type thrown by <see cref="Event{TAggregate}.Execute"/> propagate as well.
    /// In both cases, <see cref="MongoEventStoreException.AggregateType"/> and
    /// <see cref="MongoEventStoreException.AggregateId"/> name the stream, and nothing is changed.
    /// </exception>
    Task<TAggregate?> RebuildAsync(Guid aggregateId, CancellationToken cancellationToken = default);
}
